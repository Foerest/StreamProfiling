using System.Globalization;

namespace StreamProfiling.Core.Legacy;

/// <summary>
/// Preserves the 2022 naive baseline algorithm for BenchmarkDotNet comparison:
/// 3-pass disk I/O, reference-type <c>Substring</c> parsing, string interpolation rebuilds,
/// and an <c>O(N * k log k)</c> <c>OrderBy().First()</c> merge.
/// </summary>
public sealed class LegacyNaiveSorter : IExternalSorter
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
            IEnumerable<NaiveLine> sortedLines = File.ReadAllLines(file)
                .Select(x => new NaiveLine(x))
                .OrderBy(x => x);
            File.WriteAllLines(file, sortedLines.Select(x => x.Build()));
        }

        var readers = files.Select(x => new StreamReader(x)).ToList();
        try
        {
            var lines = readers.Select(x => new NaiveReaderState
            {
                Line = new NaiveLine(x.ReadLine()!),
                Reader = x,
            }).ToList();

            using var writer = new StreamWriter(outputPath);
            while (lines.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                NaiveReaderState current = lines.OrderBy(x => x.Line).First();
                writer.WriteLine(current.Line.Build());

                if (current.Reader.EndOfStream)
                {
                    current.Reader.Close();
                    lines.Remove(current);
                }
                else
                {
                    current.Line = new NaiveLine(current.Reader.ReadLine()!);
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

    private sealed class NaiveReaderState
    {
        public required NaiveLine Line { get; set; }

        public required StreamReader Reader { get; init; }
    }

    private sealed class NaiveLine : IComparable<NaiveLine>
    {
        public NaiveLine(string line)
        {
            int pos = line.IndexOf(". ", StringComparison.Ordinal);
#pragma warning disable CA1845, CA1846 // Intentionally preserves the 2022 naive Substring allocation baseline.
            Number = int.Parse(line.Substring(0, pos), NumberStyles.None, CultureInfo.InvariantCulture);
            Word = line.Substring(pos + 2);
#pragma warning restore CA1845, CA1846
        }

        public int Number { get; }

        public string Word { get; }

        public string Build() => string.Create(CultureInfo.InvariantCulture, $"{Number}. {Word}");

        public int CompareTo(NaiveLine? other)
        {
            if (other is null)
            {
                return 1;
            }

            int result = string.Compare(Word, other.Word, StringComparison.Ordinal);
            return result != 0 ? result : Number.CompareTo(other.Number);
        }
    }
}
