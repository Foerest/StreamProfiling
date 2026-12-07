using System.Globalization;

namespace StreamProfiling.Core.Legacy;

/// <summary>
/// Preserves the 2022 <c>AsyncSorter</c> baseline for BenchmarkDotNet comparison:
/// demonstrates the heap-allocated <c>record class</c> regression, unbounded <c>AsParallel().Select(async ...)</c>,
/// 3-pass disk I/O, and <c>O(N * k log k)</c> <c>OrderBy().First()</c> merge.
/// </summary>
public sealed class LegacyAsyncSorter : IExternalSorter
{
    public Task SortAsync(
        string inputPath,
        string outputPath,
        ExternalSortOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return LegacySplitter.RunWithTempDirectoryAsync(
            inputPath,
            outputPath,
            options,
            SortPartsAndMergeAsync,
            cancellationToken);
    }

    private static async Task SortPartsAndMergeAsync(string[] files, string outputPath, CancellationToken cancellationToken)
    {
        await Task.WhenAll(files.AsParallel().Select(async file =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            string[] allLines = await File.ReadAllLinesAsync(file, cancellationToken).ConfigureAwait(false);
            IEnumerable<HeapLine> sortedLines = allLines
                .Select(x => new HeapLine(x))
                .OrderBy(x => x);
            await File.WriteAllLinesAsync(file, sortedLines.Select(x => x.Build()), cancellationToken).ConfigureAwait(false);
        })).ConfigureAwait(false);

        var readers = files.Select(x => new StreamReader(x)).ToList();
        try
        {
            List<AsyncReaderState> lines = [.. await Task.WhenAll(readers.AsParallel().Select(async x => new AsyncReaderState
            {
                Line = new HeapLine((await x.ReadLineAsync(cancellationToken).ConfigureAwait(false))!),
                Reader = x,
            })).ConfigureAwait(false)];

            await using var writer = new StreamWriter(outputPath);
            while (lines.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AsyncReaderState current = lines.OrderBy(x => x.Line).First();
                await writer.WriteLineAsync(current.Line.Build().AsMemory(), cancellationToken).ConfigureAwait(false);

                string? nextLine = await current.Reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (nextLine is null)
                {
                    current.Reader.Close();
                    lines.Remove(current);
                }
                else
                {
                    current.Line = new HeapLine(nextLine);
                }
            }
        }
        finally
        {
            foreach (StreamReader r in readers)
            {
                r.Dispose();
            }
        }
    }

    private sealed class AsyncReaderState
    {
        public required HeapLine Line { get; set; }

        public required StreamReader Reader { get; init; }
    }

    private sealed record HeapLine : IComparable<HeapLine>
    {
        private readonly string _line;
        private readonly int _position;

        public HeapLine(string line)
        {
            _line = line;
            _position = line.IndexOf(". ", StringComparison.Ordinal);
            Number = int.Parse(line.AsSpan(0, _position), NumberStyles.None, CultureInfo.InvariantCulture);
        }

        public int Number { get; }

        public ReadOnlySpan<char> Word => _line.AsSpan(_position + 2);

        public string Build() => _line;

        public int CompareTo(HeapLine? other)
        {
            if (other is null)
            {
                return 1;
            }

            int result = Word.CompareTo(other.Word, StringComparison.Ordinal);
            return result != 0 ? result : Number.CompareTo(other.Number);
        }
    }
}
