# Legacy Modernization Case Study (2022 `.NET 5` → 2026 `.NET 10`)

This document records the audit and modernization of `StreamProfiling` from its original 2022 `.NET 5` profiling demo into a production-structured `.NET 10` repository with deterministic AI-agent guardrails and empirical `BenchmarkDotNet` measurements.

---

## 1. Audit of the 2022 Baseline

Inspecting the original 6-file console app surfaced six concrete correctness, scalability, and performance defects:

| Area | Original 2022 Code | Impact | 2026 Fix |
|---|---|---|---|
| **K-way merge complexity** | `lines.OrderBy(x => x.Line).First()` inside `while (lines.Count != 0)` across all 3 sorters | Re-sorted all `k` open chunk heads on every output line (`O(N · k log k)` + heavy LINQ allocations) | `PriorityQueue<StreamReader, LineRecord>` (`O(N log k)`, zero LINQ overhead) |
| **Deferred `StreamReader` leak** | `var readers = files.Select(x => new StreamReader(x));` enumerated once into `lines` and again in `finally` | `finally` opened a **second** set of handles and disposed those instead of the live readers on failure | Materialized `List<StreamReader>` populated inside `try`, disposed reliably in `finally` |
| **`AsyncSorter` regression** | Changed `ImprovedSorter`'s `readonly struct Line` into `internal record Line` (class) + unbounded `files.AsParallel().Select(async ...)` | Heap-allocated every line, loaded all chunks into RAM concurrently, and ran **1.80x slower** than the naive baseline | `readonly record struct LineRecord`, bounded `Channel<(LineRecord[], int)>`, `ArrayPool<LineRecord>`, explicit `MaxDegreeOfParallelism` |
| **3-pass disk I/O** | `Splitter` wrote unsorted chunks → `SortParts` read & overwrote every chunk → `SortResult` read every chunk again | On a 200 GB input, wasted ~400 GB of extra sequential disk read/write traffic | Single-pass streaming producer → parallel in-place `Array.Sort` workers → one temp write + one merge read (and zero temp files for single-chunk inputs) |
| **Generator defects** | `random.Next('A', 'Z')`, `random.Next(0, 10000)`, `int linesCount`, non-thread-safe `new Random()`, LINQ char arrays | Excluded `'Z'`, lowercase letters, and `10_000`; `Int32` overflowed well below 200 GB (~3.3B lines) | `long LineCount`, 52-char `[A-Za-z]` alphabet, inclusive `[MinNumber, MaxNumberInclusive]`, `string.Create`, `int.TryFormat`, optional deterministic `Seed` |
| **Benchmarking & hygiene** | Manual `Stopwatch` in `Program.cs`, no tests, no CI, no temp cleanup, EOL `net5.0`, no `LICENSE` | Unrepeatable timing, no allocation visibility, stray `1.txt..N.txt` files left on disk | `BenchmarkDotNet` (`[MemoryDiagnoser]`), `xunit.v3` test suite, `.NET 10` GitHub Actions CI + NuGet CVE check, MIT `LICENSE` |

---

## 2. AI-Assisted Engineering Workflow & Guardrails

Rather than treating AI coding agents as an unconstrained code generator, this modernization applies a **harness-first workflow** suited for production teams:

1. **Repo-as-Teacher ([`AGENTS.md`](../AGENTS.md)):** Every invariant is stated concisely alongside *why* it exists and *which symbol* owns it, paired with an explicit verification contract (`build`, `test`, CVE audit, `BenchmarkDotNet`).
2. **Compiler & Analyzer Gate ([`Directory.Build.props`](../Directory.Build.props)):** `TreatWarningsAsErrors`, `AnalysisLevel 10.0-recommended`, `EnforceCodeStyleInBuild`, Central Package Management, and deterministic builds catch subtle culture, disposal, and span issues before review.
3. **Executable Performance & Architecture Invariants ([`PerformanceInvariantTests.cs`](../tests/StreamProfiling.Tests/PerformanceInvariantTests.cs)):**
   - `LineRecord_is_a_readonly_value_type` fails CI if a future edit accidentally turns `LineRecord` back into a reference type or mutable struct.
   - `Core_assembly_has_no_cli_or_benchmark_dependencies` and `Core_assembly_does_not_reference_console_api` keep `StreamProfiling.Core` cleanly decoupled from CLI/benchmark hosts.
4. **Byte-for-Byte Regression Parity ([`ExternalMergeSorterTests.cs`](../tests/StreamProfiling.Tests/ExternalMergeSorterTests.cs)):** Verifies that single-threaded and multi-threaded `ExternalMergeSorter` runs produce byte-for-byte identical output to all three preserved 2022 baselines, plus deterministic mid-sort cancellation cleanup.
5. **Profiling-Driven Iteration (Catching Real Bottlenecks):**
   - Running `BenchmarkDotNet` (`[MemoryDiagnoser]`) on the first `.NET 10` draft immediately exposed two subtle traps:
     - Per-line `await writer.WriteLineAsync(rawLine.AsMemory(), ct)` allocated ~70 MB of async state machines across 400k line writes and caused thread-pool contention under parallel chunk writing (`968.0 ms` / `114.13 MB`).
     - Allocating `new LineRecord[MaxLinesPerChunk]` per chunk placed `160 KB+` arrays directly onto the Large Object Heap (LOH), triggering frequent Gen2 collections (`6000` per 1,000 ops).
   - Switching to `ArrayPool<LineRecord>.Shared` and buffered synchronous `StreamWriter.WriteLine` / `StreamReader.ReadLine` inside bounded workers (with periodic `CancellationToken` checks and `FlushAsync`) dropped parallel runtime from **`968.0 ms` → `294.7 ms`** (`3.3x` faster than the first draft) and cut managed allocations from **`114.13 MB` → `83.49 MB`** (and Gen2 collections from `4000` → `1000`).

---

## 3. Measured Before / After Results

Executed via `BenchmarkDotNet v0.15.8` on `200,000` lines (`20` chunks of `10,000` lines, deterministic `Seed = 42`):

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

### Why the Remaining ~83.5 MB Allocation Exists
Every line must still materialize into a UTF-16 `string` once during input batching (~22 MB for 200k lines of 20–100 ASCII chars) and once during the k-way merge pass (~22 MB), plus buffered `StreamReader` / `StreamWriter` char/byte buffers across 20 chunk handles. Pushing allocations even further below 83 MB would require moving from `StreamReader`/`string` to raw UTF-8 `PipeReader` / `ReadOnlySequence<byte>` byte-slab arenas (`Span<byte>` comparisons without UTF-16 decoding) — a clean next milestone if targeting sustained multi-GB/s NVMe throughput.

---

## 4. Follow-up: the byte-based engine

The milestone proposed above was implemented as a second engine, `Utf8ExternalSorter`, and kept next to
`ExternalMergeSorter` instead of replacing it. Reviewing this modernization at a larger scale (10M lines
and 1,500+ chunks) found two issues that the 200k-line benchmark could not show: the per-line strings make
the single reader thread GC-bound, and the single-pass merge holds every chunk file open, which fails under
a 1,024 open-file limit. Design, measurements and trade-offs: [`COMPARISON.md`](COMPARISON.md).
