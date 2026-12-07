using StreamProfiling.Core;
using StreamProfiling.Core.Legacy;

namespace StreamProfiling.Tests;

public sealed class ExternalMergeSorterTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sp-sort-tests-{Guid.NewGuid():N}");

    public ExternalMergeSorterTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SortAsync_handles_empty_input()
    {
        string input = Path.Combine(_tempDir, "empty.txt");
        string output = Path.Combine(_tempDir, "empty.sorted.txt");
        await File.WriteAllTextAsync(input, string.Empty, TestContext.Current.CancellationToken);

        var sorter = new ExternalMergeSorter();
        await sorter.SortAsync(input, output, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(output));
        Assert.Equal(0, new FileInfo(output).Length);
    }

    [Fact]
    public async Task SortAsync_sorts_single_chunk_without_creating_temp_directories()
    {
        string input = Path.Combine(_tempDir, "single.txt");
        string output = Path.Combine(_tempDir, "single.sorted.txt");
        string workDir = Path.Combine(_tempDir, "work-single");
        Directory.CreateDirectory(workDir);

        await File.WriteAllLinesAsync(
            input,
            [
                "10. Banana",
                "2. Apple",
                "10. Apple",
                "1. Apple",
            ],
            TestContext.Current.CancellationToken);

        var sorter = new ExternalMergeSorter();
        var options = new ExternalSortOptions
        {
            MaxLinesPerChunk = 100,
            WorkingDirectory = workDir,
        };

        await sorter.SortAsync(input, output, options, TestContext.Current.CancellationToken);

        string[] actual = await File.ReadAllLinesAsync(output, TestContext.Current.CancellationToken);
        Assert.Equal(["1. Apple", "2. Apple", "10. Apple", "10. Banana"], actual);
        Assert.Empty(Directory.GetDirectories(workDir));
    }

    [Fact]
    public async Task SortAsync_merges_multiple_chunks_preserving_multiset_and_cleaning_temp_directory()
    {
        string input = Path.Combine(_tempDir, "multi.txt");
        string output = Path.Combine(_tempDir, "multi.sorted.txt");
        string workDir = Path.Combine(_tempDir, "work-multi");
        Directory.CreateDirectory(workDir);

        await TestFileGenerator.GenerateAsync(
            input,
            new GeneratorOptions
            {
                LineCount = 25_000,
                WordPoolSize = 500,
                Seed = 1234,
            },
            TestContext.Current.CancellationToken);

        var sorter = new ExternalMergeSorter();
        var options = new ExternalSortOptions
        {
            MaxLinesPerChunk = 1_000,
            MaxDegreeOfParallelism = 4,
            WorkingDirectory = workDir,
        };

        await sorter.SortAsync(input, output, options, TestContext.Current.CancellationToken);

        string[] inputLines = await File.ReadAllLinesAsync(input, TestContext.Current.CancellationToken);
        string[] sortedLines = await File.ReadAllLinesAsync(output, TestContext.Current.CancellationToken);

        Assert.Equal(inputLines.Length, sortedLines.Length);
        Assert.Empty(Directory.GetDirectories(workDir));

        var previous = new LineRecord(sortedLines[0]);
        for (int i = 1; i < sortedLines.Length; i++)
        {
            var current = new LineRecord(sortedLines[i]);
            Assert.True(previous.CompareTo(current) <= 0, $"Out of order at index {i}: '{previous.RawLine}' before '{current.RawLine}'.");
            previous = current;
        }

        Dictionary<string, int> inputCounts = CountOccurrences(inputLines);
        Dictionary<string, int> outputCounts = CountOccurrences(sortedLines);
        Assert.Equal(inputCounts.Count, outputCounts.Count);
        foreach ((string line, int count) in inputCounts)
        {
            Assert.Equal(count, outputCounts[line]);
        }
    }

    [Fact]
    public async Task SortAsync_matches_all_legacy_sorters_byte_for_byte()
    {
        string input = Path.Combine(_tempDir, "parity-in.txt");
        await TestFileGenerator.GenerateAsync(
            input,
            new GeneratorOptions
            {
                LineCount = 5_000,
                WordPoolSize = 300,
                Seed = 777,
            },
            TestContext.Current.CancellationToken);

        IExternalSorter[] sorters =
        [
            new LegacyNaiveSorter(),
            new LegacySpanSorter(),
            new LegacyAsyncSorter(),
            new ExternalMergeSorter(),
            new ExternalMergeSorter(),
        ];

        ExternalSortOptions[] optionsPerSorter =
        [
            new() { MaxLinesPerChunk = 500, WorkingDirectory = _tempDir },
            new() { MaxLinesPerChunk = 500, WorkingDirectory = _tempDir },
            new() { MaxLinesPerChunk = 500, WorkingDirectory = _tempDir },
            new() { MaxLinesPerChunk = 500, MaxDegreeOfParallelism = 1, WorkingDirectory = _tempDir },
            new() { MaxLinesPerChunk = 500, MaxDegreeOfParallelism = 4, WorkingDirectory = _tempDir },
        ];

        string baselinePath = Path.Combine(_tempDir, "parity-0.txt");
        await sorters[0].SortAsync(input, baselinePath, optionsPerSorter[0], TestContext.Current.CancellationToken);
        byte[] expectedBytes = await File.ReadAllBytesAsync(baselinePath, TestContext.Current.CancellationToken);

        for (int i = 1; i < sorters.Length; i++)
        {
            string outPath = Path.Combine(_tempDir, $"parity-{i}.txt");
            await sorters[i].SortAsync(input, outPath, optionsPerSorter[i], TestContext.Current.CancellationToken);
            byte[] actualBytes = await File.ReadAllBytesAsync(outPath, TestContext.Current.CancellationToken);
            Assert.Equal(expectedBytes, actualBytes);
        }
    }

    [Fact]
    public async Task SortAsync_cleans_up_temp_directory_when_cancelled_mid_sort()
    {
        string input = Path.Combine(_tempDir, "cancel-in.txt");
        string output = Path.Combine(_tempDir, "cancel-out.txt");
        string workDir = Path.Combine(_tempDir, "work-cancel");
        Directory.CreateDirectory(workDir);

        await TestFileGenerator.GenerateAsync(
            input,
            new GeneratorOptions
            {
                LineCount = 5_000,
                WordPoolSize = 200,
                Seed = 55,
            },
            TestContext.Current.CancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int chunksWritten = 0;

        var sorter = new ExternalMergeSorter(() =>
        {
            if (Interlocked.Increment(ref chunksWritten) >= 2)
            {
                cts.Cancel();
            }
        });

        var options = new ExternalSortOptions
        {
            MaxLinesPerChunk = 500,
            MaxDegreeOfParallelism = 1,
            WorkingDirectory = workDir,
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sorter.SortAsync(input, output, options, cts.Token));

        Assert.True(chunksWritten >= 2);
        Assert.Empty(Directory.GetDirectories(workDir));
    }

    private static Dictionary<string, int> CountOccurrences(string[] lines)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            counts.TryGetValue(line, out int existing);
            counts[line] = existing + 1;
        }

        return counts;
    }
}
