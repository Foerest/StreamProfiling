using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

[assembly: InternalsVisibleTo("StreamProfiling.Tests")]

namespace StreamProfiling.Core;

/// <summary>
/// Bounded-memory external merge sort:
/// streams fixed-size pooled chunks through a bounded <see cref="Channel{T}"/> to parallel IntroSort workers,
/// then performs an <c>O(N log k)</c> k-way merge with <see cref="PriorityQueue{TElement, TPriority}"/>.
/// </summary>
public sealed class ExternalMergeSorter : IExternalSorter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly Action? _onChunkWritten;

    public ExternalMergeSorter()
        : this(onChunkWritten: null)
    {
    }

    internal ExternalMergeSorter(Action? onChunkWritten)
    {
        _onChunkWritten = onChunkWritten;
    }

    public async Task SortAsync(
        string inputPath,
        string outputPath,
        ExternalSortOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        options ??= new ExternalSortOptions();
        options.Validate();

        string? outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        using var inputStream = new FileStream(
            inputPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            options.IoBufferSizeBytes,
            FileOptions.SequentialScan);
        using var reader = new StreamReader(inputStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, options.IoBufferSizeBytes);

        (LineRecord[] firstItems, int firstCount, string? overflowLine) =
            ReadBatch(reader, options.MaxLinesPerChunk, initialLine: null, cancellationToken);

        if (firstCount == 0)
        {
            ReturnBuffer(firstItems, firstCount);
            await WriteSortedBatchAsync(outputPath, [], 0, options.IoBufferSizeBytes, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (overflowLine is null)
        {
            try
            {
                Array.Sort(firstItems, 0, firstCount);
                await WriteSortedBatchAsync(outputPath, firstItems, firstCount, options.IoBufferSizeBytes, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            finally
            {
                ReturnBuffer(firstItems, firstCount);
            }
        }

        string tempDirectory = Path.Combine(
            options.WorkingDirectory ?? Path.GetTempPath(),
            $"stream-sort-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string[] chunkPaths = await CreateSortedChunksAsync(
                reader,
                (firstItems, firstCount),
                overflowLine,
                tempDirectory,
                options,
                _onChunkWritten,
                cancellationToken).ConfigureAwait(false);

            await MergeChunksAsync(chunkPaths, outputPath, options.IoBufferSizeBytes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!options.KeepIntermediateFiles && Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    private static async Task<string[]> CreateSortedChunksAsync(
        StreamReader reader,
        (LineRecord[] Items, int Count) firstBatch,
        string initialOverflowLine,
        string tempDirectory,
        ExternalSortOptions options,
        Action? onChunkWritten,
        CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<(LineRecord[] Items, int Count)>(
            new BoundedChannelOptions(options.MaxDegreeOfParallelism)
            {
                SingleWriter = true,
                SingleReader = options.MaxDegreeOfParallelism == 1,
                FullMode = BoundedChannelFullMode.Wait,
            });

        var chunkPaths = new ConcurrentQueue<string>();
        int chunkSequence = 0;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken linkedToken = linkedCts.Token;

        Task producerTask = ProduceBatchesAsync(
            reader,
            firstBatch,
            initialOverflowLine,
            options.MaxLinesPerChunk,
            channel.Writer,
            linkedCts,
            linkedToken);

        var workerTasks = new Task[options.MaxDegreeOfParallelism];
        for (int i = 0; i < workerTasks.Length; i++)
        {
            workerTasks[i] = Task.Run(
                () => ConsumeAndSortChunksAsync(
                    channel.Reader,
                    tempDirectory,
                    options.IoBufferSizeBytes,
                    chunkPaths,
                    () => Interlocked.Increment(ref chunkSequence),
                    onChunkWritten,
                    linkedCts,
                    linkedToken),
                linkedToken);
        }

        try
        {
            await Task.WhenAll([producerTask, .. workerTasks]).ConfigureAwait(false);
        }
        finally
        {
            while (channel.Reader.TryRead(out (LineRecord[] Items, int Count) leftover))
            {
                ReturnBuffer(leftover.Items, leftover.Count);
            }
        }

        string[] orderedPaths = [.. chunkPaths];
        Array.Sort(orderedPaths, StringComparer.Ordinal);
        return orderedPaths;
    }

    private static async Task ProduceBatchesAsync(
        StreamReader reader,
        (LineRecord[] Items, int Count) firstBatch,
        string initialOverflowLine,
        int maxLinesPerChunk,
        ChannelWriter<(LineRecord[] Items, int Count)> writer,
        CancellationTokenSource linkedCts,
        CancellationToken cancellationToken)
    {
        LineRecord[]? unhandedBuffer = firstBatch.Items;
        int unhandedCount = firstBatch.Count;

        try
        {
            await writer.WriteAsync(firstBatch, cancellationToken).ConfigureAwait(false);
            unhandedBuffer = null;

            string? pendingLine = initialOverflowLine;
            while (pendingLine is not null)
            {
                (LineRecord[] items, int count, string? nextOverflow) =
                    ReadBatch(reader, maxLinesPerChunk, pendingLine, cancellationToken);
                unhandedBuffer = items;
                unhandedCount = count;

                await writer.WriteAsync((items, count), cancellationToken).ConfigureAwait(false);
                unhandedBuffer = null;
                pendingLine = nextOverflow;
            }

            writer.TryComplete();
        }
        catch (Exception ex)
        {
            if (unhandedBuffer is not null)
            {
                ReturnBuffer(unhandedBuffer, unhandedCount);
            }

            writer.TryComplete(ex);
            await linkedCts.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task ConsumeAndSortChunksAsync(
        ChannelReader<(LineRecord[] Items, int Count)> reader,
        string tempDirectory,
        int ioBufferSizeBytes,
        ConcurrentQueue<string> chunkPaths,
        Func<int> nextChunkId,
        Action? onChunkWritten,
        CancellationTokenSource linkedCts,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach ((LineRecord[] items, int count) in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    Array.Sort(items, 0, count);

                    string chunkPath = Path.Combine(tempDirectory, $"chunk_{nextChunkId():D6}.tmp");
                    await WriteSortedBatchAsync(chunkPath, items, count, ioBufferSizeBytes, cancellationToken).ConfigureAwait(false);
                    chunkPaths.Enqueue(chunkPath);
                    onChunkWritten?.Invoke();
                }
                finally
                {
                    ReturnBuffer(items, count);
                }
            }
        }
        catch
        {
            await linkedCts.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static (LineRecord[] Items, int Count, string? OverflowLine) ReadBatch(
        StreamReader reader,
        int maxLinesPerChunk,
        string? initialLine,
        CancellationToken cancellationToken)
    {
        LineRecord[] items = ArrayPool<LineRecord>.Shared.Rent(maxLinesPerChunk);
        int count = 0;

        try
        {
            if (initialLine is not null)
            {
                items[count++] = new LineRecord(initialLine);
            }

            while (count < maxLinesPerChunk)
            {
                if ((count & 0x3FF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                string? line = reader.ReadLine();
                if (line is null)
                {
                    return (items, count, null);
                }

                items[count++] = new LineRecord(line);
            }

            cancellationToken.ThrowIfCancellationRequested();
            string? overflow = reader.ReadLine();
            return (items, count, overflow);
        }
        catch
        {
            ReturnBuffer(items, count);
            throw;
        }
    }

    private static async Task WriteSortedBatchAsync(
        string destinationPath,
        LineRecord[] items,
        int count,
        int ioBufferSizeBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            ioBufferSizeBytes);
        await using var writer = new StreamWriter(stream, Utf8NoBom, ioBufferSizeBytes);

        for (int i = 0; i < count; i++)
        {
            if ((i & 0x3FF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            writer.WriteLine(items[i].RawLine);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task MergeChunksAsync(
        string[] chunkPaths,
        string outputPath,
        int ioBufferSizeBytes,
        CancellationToken cancellationToken)
    {
        var readers = new List<StreamReader>(chunkPaths.Length);
        try
        {
            var queue = new PriorityQueue<StreamReader, LineRecord>(chunkPaths.Length);

            foreach (string chunkPath in chunkPaths)
            {
                var chunkStream = new FileStream(
                    chunkPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    ioBufferSizeBytes,
                    FileOptions.SequentialScan);
                var chunkReader = new StreamReader(chunkStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, ioBufferSizeBytes);
                readers.Add(chunkReader);

                string? firstLine = chunkReader.ReadLine();
                if (firstLine is not null)
                {
                    queue.Enqueue(chunkReader, new LineRecord(firstLine));
                }
            }

            await using var outputStream = new FileStream(
                outputPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                ioBufferSizeBytes);
            await using var writer = new StreamWriter(outputStream, Utf8NoBom, ioBufferSizeBytes);

            long written = 0;
            while (queue.TryDequeue(out StreamReader? activeReader, out LineRecord current))
            {
                if ((written++ & 0x3FF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                writer.WriteLine(current.RawLine);

                string? nextLine = activeReader.ReadLine();
                if (nextLine is not null)
                {
                    queue.Enqueue(activeReader, new LineRecord(nextLine));
                }
            }

            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (StreamReader reader in readers)
            {
                reader.Dispose();
            }
        }
    }

    private static void ReturnBuffer(LineRecord[] buffer, int usedCount)
    {
        Array.Clear(buffer, 0, Math.Min(usedCount, buffer.Length));
        ArrayPool<LineRecord>.Shared.Return(buffer, clearArray: false);
    }
}
