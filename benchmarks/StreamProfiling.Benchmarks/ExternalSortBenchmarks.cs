using BenchmarkDotNet.Attributes;
using StreamProfiling.Core;
using StreamProfiling.Core.Legacy;

namespace StreamProfiling.Benchmarks;

[MemoryDiagnoser]
public class ExternalSortBenchmarks
{
    private const int MaxLinesPerChunk = 10_000;

    private string _workingDir = string.Empty;
    private string _inputPath = string.Empty;

    [Params(200_000)]
    public int LineCount { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        _workingDir = Path.Combine(Path.GetTempPath(), $"sp-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workingDir);
        _inputPath = Path.Combine(_workingDir, "input.txt");

        TestFileGenerator.GenerateAsync(
            _inputPath,
            new GeneratorOptions
            {
                LineCount = LineCount,
                WordPoolSize = 50_000,
                Seed = 42,
            }).GetAwaiter().GetResult();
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
    public Task Legacy_2022_Naive() => RunAsync(new LegacyNaiveSorter(), parallelism: 1);

    [Benchmark]
    public Task Legacy_2022_Span() => RunAsync(new LegacySpanSorter(), parallelism: 1);

    [Benchmark]
    public Task Legacy_2022_Async() => RunAsync(new LegacyAsyncSorter(), parallelism: Environment.ProcessorCount);

    [Benchmark]
    public Task Modern_2026_SingleThread() => RunAsync(new ExternalMergeSorter(), parallelism: 1);

    [Benchmark]
    public Task Modern_2026_Parallel() => RunAsync(new ExternalMergeSorter(), parallelism: Environment.ProcessorCount);

    [Benchmark]
    public Task Modern_2026_Utf8_Parallel() => RunAsync(new Utf8ExternalSorter(), parallelism: Environment.ProcessorCount);

    private async Task RunAsync(IExternalSorter sorter, int parallelism)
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
                    MaxDegreeOfParallelism = parallelism,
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
