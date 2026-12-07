using BenchmarkDotNet.Attributes;
using StreamProfiling.Core;

namespace StreamProfiling.Benchmarks;

/// <summary>
/// The two 2026 engines head to head on an input large enough for external sorting to matter
/// (2M lines, ~128 MB), with the default chunk size and with many small chunks (merge-heavy).
/// See docs/COMPARISON.md for results and analysis.
/// </summary>
[MemoryDiagnoser]
public class EngineComparisonBenchmarks
{
    private string _workingDir = string.Empty;
    private string _inputPath = string.Empty;

    [Params(2_000_000)]
    public int LineCount { get; set; }

    /// <summary>100,000 = the CLI default (20 chunks); 1,000 = 2,000 chunks, stressing the merge.</summary>
    [Params(100_000, 1_000)]
    public int MaxLinesPerChunk { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        _workingDir = Path.Combine(Path.GetTempPath(), $"sp-engines-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workingDir);
        _inputPath = Path.Combine(_workingDir, "input.txt");

        TestFileGenerator.GenerateAsync(
            _inputPath,
            new GeneratorOptions { LineCount = LineCount, WordPoolSize = 100_000, Seed = 42 })
            .GetAwaiter().GetResult();
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        if (Directory.Exists(_workingDir))
        {
            Directory.Delete(_workingDir, recursive: true);
        }
    }

    [Benchmark(Baseline = true)]
    public Task ExternalMergeSorter() => RunAsync(new ExternalMergeSorter());

    [Benchmark]
    public Task Utf8ExternalSorter() => RunAsync(new Utf8ExternalSorter());

    private async Task RunAsync(IExternalSorter sorter)
    {
        string outputPath = Path.Combine(_workingDir, $"out-{Guid.NewGuid():N}.txt");
        try
        {
            await sorter.SortAsync(
                _inputPath,
                outputPath,
                new ExternalSortOptions
                {
                    MaxLinesPerChunk = MaxLinesPerChunk,
                    MaxDegreeOfParallelism = Environment.ProcessorCount,
                    WorkingDirectory = _workingDir,
                }).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }
        }
    }
}
