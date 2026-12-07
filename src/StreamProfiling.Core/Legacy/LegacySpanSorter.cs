namespace StreamProfiling.Core.Legacy;

/// <summary>
/// Preserves the 2022 Span-optimized baseline (<c>ImprovedSorter</c>) for BenchmarkDotNet comparison:
/// uses <see cref="LineRecord"/> (<c>readonly struct</c> + <c>ReadOnlySpan&lt;char&gt;</c>),
/// still using 3-pass disk I/O and the <c>O(N * k log k)</c> <c>OrderBy().First()</c> merge.
/// </summary>
public sealed class LegacySpanSorter : IExternalSorter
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

    private static Task SortPartsAndMergeAsync(string[] files, string outputPath, CancellationToken cancellationToken)
    {
        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IEnumerable<LineRecord> sortedLines = File.ReadAllLines(file)
                .Select(x => new LineRecord(x))
                .OrderBy(x => x);
            File.WriteAllLines(file, sortedLines.Select(x => x.RawLine));
        }

        var readers = files.Select(x => new StreamReader(x)).ToList();
        try
        {
            var lines = readers.Select(x => new SpanReaderState
            {
                Line = new LineRecord(x.ReadLine()!),
                Reader = x,
            }).ToList();

            using var writer = new StreamWriter(outputPath);
            while (lines.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SpanReaderState current = lines.OrderBy(x => x.Line).First();
                writer.WriteLine(current.Line.RawLine);

                if (current.Reader.EndOfStream)
                {
                    current.Reader.Close();
                    lines.Remove(current);
                }
                else
                {
                    current.Line = new LineRecord(current.Reader.ReadLine()!);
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

        return Task.CompletedTask;
    }

    private sealed class SpanReaderState
    {
        public LineRecord Line { get; set; }

        public required StreamReader Reader { get; init; }
    }
}
