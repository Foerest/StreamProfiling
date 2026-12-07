# AI Agent Instructions (`AGENTS.md`)

> **The repository teaches the agent.** Every architectural invariant, performance guardrail, and verification command lives alongside the code so any contributor or coding agent works under the same deterministic constraints.

## Repository Layout

- `src/StreamProfiling.Core/` — Pure external merge-sort engines (`ExternalMergeSorter`, `Utf8ExternalSorter` + `Utf8/`), generator, and 2022 historical baselines (`StreamProfiling.Core.Legacy`). Zero third-party NuGet dependencies.
- `src/StreamProfiling.Cli/` — `System.CommandLine` CLI (`generate`, `sort`) wrapping `StreamProfiling.Core`.
- `tests/StreamProfiling.Tests/` — `xunit.v3` unit, byte-parity, cancellation, and architectural invariant tests.
- `benchmarks/StreamProfiling.Benchmarks/` — `BenchmarkDotNet` (`[MemoryDiagnoser]`) suite comparing 2022 baselines against the modernized .NET 10 pipeline.
- `docs/MODERNIZATION.md` — Legacy audit, AI-assisted engineering workflow, and measured performance deltas.
- `docs/COMPARISON.md` — `ExternalMergeSorter` vs `Utf8ExternalSorter`: design, measurements, trade-offs.

## Performance & Architecture Invariants

1. **`LineRecord` must remain a `readonly record struct`.**
   *Why:* Heap-allocating line wrappers (`record class`) caused the 2022 `AsyncSorter` GC regression. Enforced automatically by `PerformanceInvariantTests.LineRecord_is_a_readonly_value_type`.
2. **K-way merges must be `O(N log k)` (a heap), never a re-sort of the chunk heads.**
   *Why:* Calling `OrderBy().First()` per output line degrades merging `k` chunks to `O(N · k log k)`. `ExternalMergeSorter.MergeChunksAsync` uses `PriorityQueue<StreamReader, LineRecord>`; `Utf8ExternalSorter` uses `Utf8RunMerger.MergeHeap` over run indices.
   **Two engines are kept on purpose** for comparison (`docs/COMPARISON.md`): `ExternalMergeSorter` (string-based) and `Utf8ExternalSorter` (byte-based). Any change to sorting or parsing must keep their output identical; `Utf8ExternalSorterTests` checks this.
3. **Materialize `StreamReader` collections before entering `try/finally`.**
   *Why:* Iterating a deferred `IEnumerable<StreamReader>` inside `finally` opens brand-new handles instead of disposing the opened ones.
4. **Bound memory and concurrency with `Channel<T>`, `ArrayPool<LineRecord>`, and `MaxDegreeOfParallelism`.**
   *Why:* Unbounded `AsParallel().Select(async ...)` over `File.ReadAllLines` exhausts RAM on multi-gigabyte files, unpooled chunk arrays trigger LOH/Gen2 GC churn, and per-line `StreamWriter.WriteLineAsync` allocates `Task` state machines per line. See `ExternalMergeSorter`.
   **Bound the merge as well as the split.** A single-pass merge opens one file and its buffers per chunk; `ExternalMergeSorter` does this (known limitation, see `docs/COMPARISON.md`), so very large inputs can hit the OS open-file limit. `Utf8ExternalSorter` merges in passes of at most `Utf8SorterSettings.MergeFanIn` runs. New merge code must cap open files.
5. **Use `long` for line counts and `CultureInfo.InvariantCulture` / `StringComparison.Ordinal`.**
   *Why:* Files up to 200 GB exceed `Int32.MaxValue` (~3.3B lines), and culture-sensitive parsing/sorting breaks determinism. See `GeneratorOptions.LineCount` and `LineRecord.CompareTo`.
6. **Keep `StreamProfiling.Core` pure.**
   *Why:* Core must remain usable from services, CLIs, and benchmarks with zero `System.Console`, `System.CommandLine`, or `BenchmarkDotNet` coupling. Enforced by `PerformanceInvariantTests`.
7. **Never fabricate benchmark metrics or skip verification.**
   *Why:* Claims in `README.md`, `docs/MODERNIZATION.md`, and PRs must come directly from real `BenchmarkDotNet` and `dotnet test` runs.

## Verification Contract

Changes are not complete until all checks pass with zero warnings (`TreatWarningsAsErrors` is enabled in `Directory.Build.props`):

```bash
dotnet restore StreamProfiling.slnx
dotnet build StreamProfiling.slnx --no-restore -c Release
dotnet test --solution StreamProfiling.slnx --no-build -c Release
dotnet list StreamProfiling.slnx package --vulnerable --include-transitive
```

On hosts without a local .NET 10 SDK, run the exact same commands inside the official SDK container:

```bash
docker run --rm -v "${PWD}:/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
  sh -c "dotnet build StreamProfiling.slnx -c Release && dotnet test --solution StreamProfiling.slnx --no-build -c Release"
```

Any change touching sorting, parsing, or I/O buffering must also run `BenchmarkDotNet` (`[MemoryDiagnoser]`) to verify CPU and allocation impact:

```bash
dotnet run -c Release --project benchmarks/StreamProfiling.Benchmarks -- --filter *ExternalSortBenchmarks* --job short
```
