using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using StreamProfiling.Core;

namespace StreamProfiling.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        RootCommand rootCommand = BuildRootCommand();
        return await rootCommand.Parse(args).InvokeAsync().ConfigureAwait(false);
    }

    private static RootCommand BuildRootCommand()
    {
        var root = new RootCommand("High-throughput external merge sort and synthetic dataset generator (.NET 10).");
        root.Subcommands.Add(BuildGenerateCommand());
        root.Subcommands.Add(BuildSortCommand());
        return root;
    }

    private static Command BuildGenerateCommand()
    {
        var outputOption = new Option<string>("--output")
        {
            Description = "Output file path to create.",
            Required = true,
        };
        var linesOption = new Option<long>("--lines")
        {
            Description = "Number of '<Number>. <Word>' lines to generate.",
            Required = true,
        };
        var seedOption = new Option<int?>("--seed")
        {
            Description = "Optional PRNG seed for deterministic output.",
        };

        var command = new Command("generate", "Generate a synthetic dataset for external sorting.");
        command.Options.Add(outputOption);
        command.Options.Add(linesOption);
        command.Options.Add(seedOption);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            string output = parseResult.GetValue(outputOption)!;
            long lines = parseResult.GetValue(linesOption);
            int? seed = parseResult.GetValue(seedOption);

            var options = new GeneratorOptions
            {
                LineCount = lines,
                Seed = seed,
            };

            return await RunMeasuredAsync(
                async ct =>
                {
                    await TestFileGenerator.GenerateAsync(output, options, ct).ConfigureAwait(false);
                    return lines;
                },
                (elapsed, count) =>
                {
                    double rate = elapsed.TotalSeconds > 0 ? count / elapsed.TotalSeconds : count;
                    Console.WriteLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"Generated {count:N0} lines to '{output}' in {elapsed.TotalSeconds:F2}s ({rate:N0} lines/s)."));
                },
                cancellationToken).ConfigureAwait(false);
        });

        return command;
    }

    private static Command BuildSortCommand()
    {
        var inputOption = new Option<string>("--input")
        {
            Description = "Input file path to sort.",
            Required = true,
        };
        var outputOption = new Option<string>("--output")
        {
            Description = "Destination file path for sorted output.",
            Required = true,
        };
        var chunkLinesOption = new Option<int>("--chunk-lines")
        {
            Description = "Maximum lines buffered per sorted chunk.",
            DefaultValueFactory = _ => 100_000,
        };
        var parallelismOption = new Option<int>("--parallelism")
        {
            Description = "Maximum parallel chunk-sorting workers.",
            DefaultValueFactory = _ => Math.Max(1, Environment.ProcessorCount / 2),
        };

        var engineOption = new Option<string>("--engine")
        {
            Description = "Sort engine: 'merge' (ExternalMergeSorter, string-based) or 'utf8' (Utf8ExternalSorter, byte-based). See docs/COMPARISON.md.",
            DefaultValueFactory = _ => "merge",
        };
        engineOption.AcceptOnlyFromAmong("merge", "utf8");

        var command = new Command("sort", "Sort a dataset using bounded-memory parallel chunks and a k-way merge.");
        command.Options.Add(inputOption);
        command.Options.Add(outputOption);
        command.Options.Add(chunkLinesOption);
        command.Options.Add(parallelismOption);
        command.Options.Add(engineOption);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            string input = parseResult.GetValue(inputOption)!;
            string output = parseResult.GetValue(outputOption)!;
            int chunkLines = parseResult.GetValue(chunkLinesOption);
            int parallelism = parseResult.GetValue(parallelismOption);
            string engine = parseResult.GetValue(engineOption)!;

            var options = new ExternalSortOptions
            {
                MaxLinesPerChunk = chunkLines,
                MaxDegreeOfParallelism = parallelism,
            };

            IExternalSorter sorter = engine == "utf8" ? new Utf8ExternalSorter() : new ExternalMergeSorter();

            return await RunMeasuredAsync(
                async ct =>
                {
                    await sorter.SortAsync(input, output, options, ct).ConfigureAwait(false);
                    return 0L;
                },
                (elapsed, _) =>
                {
                    Console.WriteLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"Sorted '{input}' -> '{output}' in {elapsed.TotalSeconds:F2}s (engine={engine}, chunkLines={chunkLines:N0}, parallelism={parallelism})."));
                },
                cancellationToken).ConfigureAwait(false);
        });

        return command;
    }

    private static async Task<int> RunMeasuredAsync(
        Func<CancellationToken, Task<long>> action,
        Action<TimeSpan, long> onSuccess,
        CancellationToken cancellationToken)
    {
        try
        {
            long startedAt = Stopwatch.GetTimestamp();
            long result = await action(cancellationToken).ConfigureAwait(false);
            TimeSpan elapsed = Stopwatch.GetElapsedTime(startedAt);
            onSuccess(elapsed, result);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync("Operation cancelled.").ConfigureAwait(false);
            return 130;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException)
        {
            await Console.Error.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }
}
