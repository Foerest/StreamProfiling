# StreamProfiling (.NET 10 External Merge Sort & Profiling Benchmark)

A high-throughput, bounded-memory external merge sort and synthetic dataset generator in C# / .NET 10, originally built in 2022 as a [profiling talk demo](https://docs.google.com/presentation/d/1VBbplROzFrPoDl5u4g0zTv-tdqwRxQ0QywEoAIoRJoA/edit?usp=sharing) and modernized in 2026 with deterministic AI-agent engineering guardrails, `xunit.v3` tests, GitHub Actions CI, and `BenchmarkDotNet` (`[MemoryDiagnoser]`).

## Problem Statement

1. **Generate** a text file up to **200 GB** (taking line count as input) where every line follows `<Number>. <AlphabetWord>`:
   - `Number` in `[0, 10_000]` (inclusive)
   - `AlphabetWord` length in `[20, 100]` (inclusive, mixed-case ASCII letters `A–Z`, `a–z`)
   - Example: `1234. ABCdeofgrevdfknDSAgfdnk`
2. **Sort** the file by `AlphabetWord` (`StringComparison.Ordinal`), breaking ties by `Number` numerically — under **strictly bounded RAM** and minimal disk I/O.

## Architecture

Instead of the legacy 3-pass split → reload-and-sort → `O(N · k log k)` merge flow, `ExternalMergeSorter` uses a **single-pass split-and-sort pipeline** with pooled LOH buffers followed by an **`O(N log k)` k-way merge**:

```mermaid
flowchart LR
  IN["Input File (up to 200 GB)"] --> PROD["Streaming Reader<br/>(ArrayPool&lt;LineRecord&gt; batches)"]
  PROD --> CH["Bounded Channel<br/>(capacity = MaxDegreeOfParallelism)"]
  CH --> W1["Worker 1<br/>Array.Sort + Buffered Write"]
  CH --> W2["Worker N<br/>Array.Sort + Buffered Write"]
  W1 --> RUNS["Sorted Temp Runs<br/>(cleaned in finally)"]
  W2 --> RUNS
  RUNS --> PQ["K-Way Merge<br/>PriorityQueue&lt;StreamReader, LineRecord&gt;"]
  PQ --> OUT["Sorted Output File"]
```

Key design choices:
- **Zero-copy `readonly record struct LineRecord`** using `ReadOnlySpan<char>` slicing over the raw line — no per-line `Substring` allocations and no struct boxing during `Array.Sort` or `PriorityQueue` operations.
- **Pooled chunk buffers (`ArrayPool<LineRecord>.Shared`)** bounded by `Channel` capacity — eliminates repeated Large Object Heap (LOH) allocations and cuts Gen2 GC collections.
- **Single-chunk fast path** — inputs fitting within `MaxLinesPerChunk` are sorted in-place and streamed directly to output without creating temp directories or intermediate files.
- **Safe resource lifecycle** — materialized `List<StreamReader>` with guaranteed disposal and temp-directory deletion in `finally`, even under `CancellationToken` cancellation.

## Measured Benchmarks (`BenchmarkDotNet`)

Comparing the preserved 2022 baselines (`StreamProfiling.Core.Legacy`) against the modernized .NET 10 `ExternalMergeSorter` on **200,000 lines split into 20 chunks (`MaxLinesPerChunk = 10,000`)**:

```text
BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat) (container)
Intel Xeon CPU E3-1505M v6 3.00GHz, 1 CPU, 8 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v3

Job=ShortRun  IterationCount=3  LaunchCount=1
WarmupCount=3
```

| Method | LineCount | Mean | Error | StdDev | Ratio | RatioSD | Gen0 | Gen1 | Gen2 | Allocated | Alloc Ratio |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `Legacy_2022_Naive` | 200000 | 654.8 ms | 2,673.9 ms | 146.57 ms | 1.04 | 0.30 | 56000.0000 | 12000.0000 | 5000.0000 | 264.56 MB | 1.00 |
| `Legacy_2022_Span` | 200000 | 565.0 ms | 1,054.9 ms | 57.82 ms | 0.89 | 0.20 | 26000.0000 | 6000.0000 | 3000.0000 | 128.17 MB | 0.48 |
| `Legacy_2022_Async` | 200000 | 1,134.0 ms | 730.6 ms | 40.05 ms | 1.80 | 0.38 | 38000.0000 | 8000.0000 | 3000.0000 | 168.22 MB | 0.64 |
| `Modern_2026_SingleThread` | 200000 | 317.5 ms | 812.8 ms | 44.55 ms | 0.50 | 0.12 | 17000.0000 | 10000.0000 | 5000.0000 | 83.46 MB | 0.32 |
| **`Modern_2026_Parallel`** | **200000** | **294.7 ms** | **306.8 ms** | **16.82 ms** | **0.47** | **0.10** | **13000.0000** | **5000.0000** | **1000.0000** | **83.49 MB** | **0.32** |

Highlights:
- **2.2x faster** than `Legacy_2022_Naive` and **3.8x faster** than `Legacy_2022_Async` (which suffered from `record class` heap allocations, unbounded `AsParallel().Select(async ...)`, and per-line `WriteLineAsync` overhead).
- **68% lower managed allocations** (`264.56 MB` → `83.49 MB`), **77% fewer Gen0 collections**, and **80% fewer Gen2 collections** (`5000` → `1000`).

## Two Engines, Compared

The repository keeps a second, independent implementation next to `ExternalMergeSorter`:
**`Utf8ExternalSorter`** works on raw UTF-8 bytes (no string per line) and merges in bounded passes
(at most 128 open runs). Both implement `IExternalSorter`, produce identical output, and can be picked
with `sort --engine merge|utf8`.

| 10M lines (637 MB), CLI defaults | `ExternalMergeSorter` | `Utf8ExternalSorter` |
|---|---:|---:|
| Time (3 runs) | 12.6 / 12.6 / 13.4 s | 7.0 / 8.7 / 6.7 s |
| Peak memory | 371–408 MB | 120–121 MB |
| 1,500 chunks under `ulimit -n 1024` | ❌ `Too many open files` | ✅ |

Design, BenchmarkDotNet results, trade-offs (including when the string-based engine is the better
choice) and known limitations: **[`docs/COMPARISON.md`](docs/COMPARISON.md)**.

## Quick Start

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (pinned via `global.json`), **or** Docker (`mcr.microsoft.com/dotnet/sdk:10.0`).

### Build & Test

```bash
dotnet restore StreamProfiling.slnx
dotnet build StreamProfiling.slnx --no-restore -c Release
dotnet test --solution StreamProfiling.slnx --no-build -c Release
```

Or run completely self-contained via Docker:

```bash
docker run --rm -v "${PWD}:/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
  sh -c "dotnet build StreamProfiling.slnx -c Release && dotnet test --solution StreamProfiling.slnx --no-build -c Release"
```

### CLI Usage

```bash
# Generate 1,000,000 synthetic lines deterministically
dotnet run -c Release --project src/StreamProfiling.Cli -- \
  generate --output sample.generated.txt --lines 1000000 --seed 42

# Sort with bounded chunks (100k lines/chunk) and 4 parallel workers
dotnet run -c Release --project src/StreamProfiling.Cli -- \
  sort --input sample.generated.txt --output sample.sorted.txt --chunk-lines 100000 --parallelism 4

# Same, with the byte-based engine (see docs/COMPARISON.md)
dotnet run -c Release --project src/StreamProfiling.Cli -- \
  sort --input sample.generated.txt --output sample.sorted.txt --engine utf8
```

### Run Benchmarks

```bash
dotnet run -c Release --project benchmarks/StreamProfiling.Benchmarks -- \
  --filter *ExternalSortBenchmarks* --job short

# The two 2026 engines head to head on 2M lines
dotnet run -c Release --project benchmarks/StreamProfiling.Benchmarks -- \
  --filter *EngineComparisonBenchmarks* --job short
```

## AI-Agentic Engineering & Guardrails

This repository doubles as a practical example of **spec- and guardrail-driven legacy modernization** with AI coding agents:
- [`AGENTS.md`](AGENTS.md) defines the repository layout, non-negotiable invariants (with rationale and exact symbols), and the mandatory verification contract.
- [`PerformanceInvariantTests.cs`](tests/StreamProfiling.Tests/PerformanceInvariantTests.cs) enforces key performance and boundary rules in CI (for example, asserting `LineRecord` remains a `readonly` value type so no refactor can silently reintroduce the 2022 `record class` regression, and verifying `StreamProfiling.Core` stays free of CLI/console/benchmark dependencies).
- [`Directory.Build.props`](Directory.Build.props) + [`.github/workflows/ci.yml`](.github/workflows/ci.yml) enforce `TreatWarningsAsErrors`, `AnalysisLevel 10.0-recommended`, `xunit.v3` parity & cancellation tests, and NuGet CVE auditing on every PR.
- [`docs/MODERNIZATION.md`](docs/MODERNIZATION.md) documents the full legacy defect audit, agent workflow, profiling catches, and before/after metrics.

## License

[MIT](LICENSE)
