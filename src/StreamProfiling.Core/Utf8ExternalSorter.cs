using System.Collections.Concurrent;
using StreamProfiling.Core.Utf8;

namespace StreamProfiling.Core;

/// <summary>
/// Alternative external merge sort that works on raw UTF-8 bytes instead of strings.
/// Kept side by side with <see cref="ExternalMergeSorter"/> for comparison: see <c>docs/COMPARISON.md</c>.
/// <list type="number">
/// <item>Split: one reader thread copies input bytes into reusable chunk buffers and cuts them at line
/// boundaries; parallel workers index each chunk as <c>(offset, length, number)</c> entries, sort the
/// entries with a vectorized byte comparison and write a sorted run. No string is created per line,
/// so the GC has almost nothing to do.</item>
/// <item>Merge: k-way merge with a binary heap of run indices (<c>O(log k)</c> per line), in several
/// passes of at most <see cref="Utf8SorterSettings.MergeFanIn"/> runs, so open file handles and merge
/// buffers stay bounded for any input size.</item>
/// </list>
/// Output always uses <c>\n</c> line endings; <c>\r\n</c> input and a UTF-8 BOM are accepted.
/// </summary>
public sealed class Utf8ExternalSorter : IExternalSorter
{
    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private readonly Utf8SorterSettings _settings;
    private readonly Action? _onRunWritten;

    public Utf8ExternalSorter(Utf8SorterSettings? settings = null)
        : this(settings, onRunWritten: null)
    {
    }

    internal Utf8ExternalSorter(Utf8SorterSettings? settings, Action? onRunWritten)
    {
        _settings = settings ?? new Utf8SorterSettings();
        _settings.Validate();
        _onRunWritten = onRunWritten;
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

        string tempDirectory = Path.Combine(
            options.WorkingDirectory ?? Path.GetTempPath(),
            $"utf8-sort-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);
        try
        {
            List<string> runs = await SplitIntoSortedRunsAsync(inputPath, tempDirectory, options, cancellationToken)
                .ConfigureAwait(false);
            await MergeAsync(runs, outputPath, tempDirectory, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!options.KeepIntermediateFiles && Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    private async Task<List<string>> SplitIntoSortedRunsAsync(
        string inputPath, string tempDirectory, ExternalSortOptions options, CancellationToken ct)
    {
        var runFiles = new List<string>();
        var workers = new List<Task>();
        // At most MaxDegreeOfParallelism buffers are being sorted and one is being filled.
        var buffers = new ConcurrentBag<byte[]>();
        var entryTables = new ConcurrentBag<Utf8ChunkSorter.Entry[]>();
        using var slots = new SemaphoreSlim(options.MaxDegreeOfParallelism);

        try
        {
            using var input = new FileStream(
                inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.SequentialScan);

            // The reader is the only serial part of this phase, so it only copies bytes and finds the cut
            // point; parsing and sorting happen in the workers.
            // Read about one chunk's worth of bytes at a time so a MaxLinesPerChunk cut doesn't leave a large
            // remainder to copy into the next buffer. Updated from the real average line length.
            int estimatedLineBytes = 128;
            // Buffers are sized for MaxLinesPerChunk lines, not ChunkBufferBytes: small chunks must not cost
            // 32 MB each. They grow, up to ChunkBufferBytes, if lines turn out longer than estimated.
            int bufferSize = ChunkBufferSizeFor(options.MaxLinesPerChunk, estimatedLineBytes);
            byte[] carry = new byte[bufferSize];
            int carryLength = 0;
            long nextLineNumber = 1;
            bool firstChunk = true;
            bool endOfInput = false;

            while (!endOfInput || carryLength > 0)
            {
                ct.ThrowIfCancellationRequested();
                byte[] buffer = buffers.TryTake(out byte[]? reused) && reused.Length >= bufferSize
                    ? reused
                    : new byte[bufferSize];
                carry.AsSpan(0, carryLength).CopyTo(buffer);
                int filled = carryLength;

                if (!endOfInput)
                {
                    long wanted = ((long)options.MaxLinesPerChunk * estimatedLineBytes) + 4096;
                    int target = (int)Math.Clamp(wanted, carryLength + 1L, buffer.Length);
                    int read = ReadFully(input, buffer.AsSpan(filled, target - filled));
                    filled += read;
                    endOfInput = filled < target;
                }

                if (firstChunk)
                {
                    firstChunk = false;
                    if (buffer.AsSpan(0, filled).StartsWith(Utf8Bom))
                    {
                        buffer.AsSpan(Utf8Bom.Length, filled - Utf8Bom.Length).CopyTo(buffer);
                        filled -= Utf8Bom.Length;
                    }
                }

                int cut = FindCut(buffer.AsSpan(0, filled), options.MaxLinesPerChunk, endOfInput, out int lines);
                while (cut == 0 && !endOfInput)
                {
                    // Not a single complete line yet: read more, growing the buffer up to ChunkBufferBytes.
                    if (filled == buffer.Length)
                    {
                        if (buffer.Length >= _settings.ChunkBufferBytes)
                        {
                            throw new FormatException(
                                $"Line {nextLineNumber} is longer than the chunk buffer ({_settings.ChunkBufferBytes} bytes).");
                        }

                        Array.Resize(ref buffer, (int)Math.Min(_settings.ChunkBufferBytes, buffer.Length * 2L));
                        bufferSize = Math.Max(bufferSize, buffer.Length);
                    }

                    int read = ReadFully(input, buffer.AsSpan(filled));
                    endOfInput = read < buffer.Length - filled;
                    filled += read;
                    cut = FindCut(buffer.AsSpan(0, filled), options.MaxLinesPerChunk, endOfInput, out lines);
                }

                carryLength = filled - cut;
                if (carryLength > carry.Length)
                {
                    carry = new byte[buffer.Length];
                }

                buffer.AsSpan(cut, carryLength).CopyTo(carry);

                if (lines == 0)
                {
                    buffers.Add(buffer);
                    continue;
                }

                estimatedLineBytes = Math.Max(1, cut / lines);
                // Longer lines than guessed: let later buffers hold a full MaxLinesPerChunk chunk.
                bufferSize = Math.Max(bufferSize, ChunkBufferSizeFor(options.MaxLinesPerChunk, estimatedLineBytes + (estimatedLineBytes / 4)));
                long firstLine = nextLineNumber;
                nextLineNumber += lines;
                if (!await StartWorkerAsync(buffer, cut, firstLine).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch
        {
            // Let running workers finish before the caller deletes the temp folder under them.
            await Task.WhenAll(workers).ContinueWith(static _ => { }, TaskScheduler.Default).ConfigureAwait(false);
            throw;
        }

        await Task.WhenAll(workers).ConfigureAwait(false);
        return runFiles;

        // Returns false when an earlier chunk already failed, so a bad line stops the read early
        // instead of after the whole (possibly huge) file.
        async Task<bool> StartWorkerAsync(byte[] buffer, int length, long firstLineNumber)
        {
            await slots.WaitAsync(ct).ConfigureAwait(false);
            if (workers.Exists(static w => w.IsFaulted))
            {
                slots.Release();
                buffers.Add(buffer);
                return false;
            }

            string path = Path.Combine(tempDirectory, $"run_{runFiles.Count:D6}.tmp");
            runFiles.Add(path);
            workers.Add(Task.Run(() =>
            {
                Utf8ChunkSorter.Entry[] entries = entryTables.TryTake(out var table) ? table : [];
                try
                {
                    Utf8ChunkSorter.SortAndWrite(buffer, length, firstLineNumber, ref entries, path, options.IoBufferSizeBytes);
                    _onRunWritten?.Invoke();
                }
                finally
                {
                    entryTables.Add(entries);
                    buffers.Add(buffer);
                    slots.Release();
                }
            }, CancellationToken.None));
            return true;
        }
    }

    private int ChunkBufferSizeFor(int maxLines, int bytesPerLine) =>
        (int)Math.Min(_settings.ChunkBufferBytes, Math.Max(64 * 1024, ((long)maxLines * bytesPerLine) + 4096));

    /// <summary>
    /// Index just past the last complete line to hand over: at most <paramref name="maxLines"/> lines.
    /// At end of input an unterminated last line counts as complete.
    /// </summary>
    internal static int FindCut(ReadOnlySpan<byte> data, int maxLines, bool endOfInput, out int lines)
    {
        int position = 0;
        lines = 0;
        while (lines < maxLines)
        {
            int newline = data[position..].IndexOf((byte)'\n');
            if (newline < 0)
            {
                if (endOfInput && position < data.Length)
                {
                    lines++;
                    return data.Length;
                }

                break;
            }

            position += newline + 1;
            lines++;
        }

        return position;
    }

    private async Task MergeAsync(
        List<string> runs, string outputPath, string tempDirectory, ExternalSortOptions options, CancellationToken ct)
    {
        if (runs.Count == 0)
        {
            await File.WriteAllBytesAsync(outputPath, [], ct).ConfigureAwait(false);
            return;
        }

        // Reduce to at most MergeFanIn runs so the final merge never holds too many handles open.
        for (int pass = 1; runs.Count > _settings.MergeFanIn; pass++)
        {
            string[][] groups = [.. runs.Chunk(_settings.MergeFanIn)];
            string[] merged = new string[groups.Length];
            int currentPass = pass;

            await Parallel.ForAsync(
                0,
                groups.Length,
                new ParallelOptions { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism, CancellationToken = ct },
                (i, token) =>
                {
                    merged[i] = Path.Combine(tempDirectory, $"merge_{currentPass}_{i:D6}.tmp");
                    Utf8RunMerger.Merge(groups[i], merged[i], options.IoBufferSizeBytes, token);
                    if (!options.KeepIntermediateFiles)
                    {
                        foreach (string file in groups[i])
                        {
                            File.Delete(file);
                        }
                    }

                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);

            runs = [.. merged];
        }

        if (runs.Count == 1 && !options.KeepIntermediateFiles)
        {
            File.Move(runs[0], outputPath, overwrite: true);
            return;
        }

        Utf8RunMerger.Merge(runs, outputPath, options.IoBufferSizeBytes, ct);
    }

    private static int ReadFully(Stream stream, Span<byte> destination)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = stream.Read(destination[total..]);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
