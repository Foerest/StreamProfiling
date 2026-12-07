# Two Solutions Compared: `ExternalMergeSorter` vs `Utf8ExternalSorter`

The repository keeps **two independent 2026 implementations** of the same task side by side, both behind
`IExternalSorter` and the same `ExternalSortOptions`:

| | `ExternalMergeSorter` | `Utf8ExternalSorter` |
|---|---|---|
| Unit of work | one UTF-16 `string` per line (`LineRecord`) | raw UTF-8 bytes; a line is `(offset, length, number)` into a chunk buffer |
| Split phase | reader thread decodes + parses lines → bounded `Channel` → workers `Array.Sort` | reader thread only copies bytes and finds the cut → workers parse, sort and write |
| Chunk memory | `ArrayPool<LineRecord>` + the line strings | reusable `byte[]` buffers + a 16-byte entry per line |
| Comparison | `ReadOnlySpan<char>.CompareTo(Ordinal)` | `ReadOnlySpan<byte>.SequenceCompareTo` (vectorized memcmp) |
| Merge | single pass, `PriorityQueue<StreamReader, LineRecord>`, **all chunks open at once** | passes of at most `MergeFanIn` (128) runs, hand-rolled min-heap of run indices |
| Single-chunk input | fast path, no temp files | goes through one run + `File.Move` |
| Output newline | `Environment.NewLine` | always `\n` |
| Malformed line error | message without position | `Line 501 is not in '<Number>. <Word>' format…` |

Both produce the same order: word by ordinal comparison (= byte order for the ASCII data this task
generates), then number. `Utf8ExternalSorterTests` checks that the outputs are line-for-line identical
across chunk sizes, parallelism and merge fan-in, and that `Utf8LineFormat` orders 5,000 random line
pairs exactly like `LineRecord`.

## Why a second engine

`docs/MODERNIZATION.md` ends with the observation that every line still becomes a `string` twice, and
names the next step: *raw UTF-8 … `Span<byte>` comparisons without UTF-16 decoding*. Profiling
`ExternalMergeSorter` on larger inputs showed that this is the dominant cost, not a detail:

- Reading 10M lines with `StreamReader.ReadLine` alone took **1.2 s**; reading them *and keeping them alive
  in chunks* took **3.7–4.0 s**. Millions of strings that survive a few collections get promoted and
  copied by the GC, and adding sort workers does not help because the reader thread is the bottleneck.
- The single-pass merge opens every chunk file at once. With the CLI default of 100,000 lines per chunk,
  the 200 GB target of the task is ~30,000 chunks: ~30,000 open files and roughly 0.5 MB of
  `FileStream` + `StreamReader` buffers per file.

`Utf8ExternalSorter` addresses both: no per-line strings, and a merge whose open files and buffers are
capped by `MergeFanIn` regardless of input size.

## Measurements

Environment for every number below: Intel Xeon E3-1505M v6 (4 cores / 8 threads), Docker container
(`mcr.microsoft.com/dotnet/sdk:10.0`, 7 GB RAM), .NET 10.0.15, Release builds. Inputs come from
`TestFileGenerator` with a fixed seed. Docker-on-laptop timings are noisy; that is why every CLI run is
listed and BenchmarkDotNet's error columns are kept.

### 1. Open-file limit (correctness at scale)

300,000 lines, `--chunk-lines 200` (1,500 chunks), under `ulimit -n 1024` (the default on many Linux
systems):

| Engine | Result |
|---|---|
| `ExternalMergeSorter` | ❌ `Too many open files : '…/chunk_000977.tmp'` |
| `Utf8ExternalSorter` | ✅ sorted in 1.67 s |

This is the 200 GB scenario in miniature: what matters is the number of chunks, not the file size.
`Utf8ExternalSorterTests.SortAsync_merges_more_runs_than_the_fan_in_in_several_passes_and_cleans_up`
covers the multi-pass merge (300 runs, fan-in 4).

### 2. 10,000,000 lines (637 MB), CLI defaults

`sort --input in.txt --output out.txt --engine <merge|utf8>` (100,000 lines per chunk, parallelism 4).
Peak RSS is the process's `VmHWM`.

| Run | `ExternalMergeSorter` | `Utf8ExternalSorter` |
|---|---:|---:|
| 1 | 12.63 s, 371 MB | 7.01 s, 121 MB |
| 2 | 12.61 s, 381 MB | 8.69 s, 120 MB |
| 3 | 13.37 s, 408 MB | 6.68 s, 121 MB |

Outputs were byte-identical after normalising `\r\n`. **About 1.7x faster with about 3x less peak memory.**
For reference, GNU `sort` (C locale, 8 threads) took ~10 s on the same file in the same container.

### 3. BenchmarkDotNet: engines head to head (`EngineComparisonBenchmarks`, 2M lines, ~128 MB)

```text
BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat) (container)
Intel Xeon CPU E3-1505M v6 3.00GHz, 1 CPU, 8 logical and 4 physical cores
Job=ShortRun  IterationCount=3  LaunchCount=1  WarmupCount=3
```

| Method | MaxLinesPerChunk | Mean | Error | StdDev | Ratio | Gen0 | Gen1 | Gen2 | Allocated | Alloc Ratio |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `ExternalMergeSorter` | 100,000 (20 chunks) | 2.574 s | 3.571 s | 0.196 s | 1.00 | 126000 | 26000 | 1000 | 621.85 MB | 1.00 |
| **`Utf8ExternalSorter`** | 100,000 (20 chunks) | **1.509 s** | 3.832 s | 0.210 s | **0.59** | 2000 | 2000 | 2000 | **158.10 MB** | **0.25** |
| `ExternalMergeSorter` | 1,000 (2,000 chunks) | 4.099 s | 6.637 s | 0.364 s | 1.01 | 192000 | 172000 | 83000 | 2,856.62 MB | 1.00 |
| **`Utf8ExternalSorter`** | 1,000 (2,000 chunks) | **2.416 s** | 4.804 s | 0.263 s | **0.59** | 78000 | 67000 | 56000 | **382.92 MB** | **0.13** |

ShortRun has only 3 iterations, so the 99.9% error intervals are wide; the per-iteration standard
deviations (≤ 0.36 s) are small compared with the differences between engines.

### 4. BenchmarkDotNet: original suite with the new engine added (`ExternalSortBenchmarks`, 200k lines)

| Method | Mean | Error | StdDev | Ratio | Gen0 | Gen1 | Gen2 | Allocated | Alloc Ratio |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `Legacy_2022_Naive` | 486.6 ms | 164.82 ms | 9.03 ms | 1.00 | 56000 | 12000 | 5000 | 264.56 MB | 1.00 |
| `Legacy_2022_Span` | 411.1 ms | 623.13 ms | 34.16 ms | 0.84 | 26000 | 6000 | 3000 | 128.17 MB | 0.48 |
| `Legacy_2022_Async` | 578.4 ms | 234.49 ms | 12.85 ms | 1.19 | 37000 | 7000 | 2000 | 168.32 MB | 0.64 |
| `Modern_2026_SingleThread` | 240.3 ms | 98.53 ms | 5.40 ms | 0.49 | 15500 | 8000 | 3000 | 83.46 MB | 0.32 |
| `Modern_2026_Parallel` | 237.9 ms | 225.50 ms | 12.36 ms | 0.49 | 14000 | 5000 | 1500 | 83.50 MB | 0.32 |
| **`Modern_2026_Utf8_Parallel`** | **143.0 ms** | 651.76 ms | 35.73 ms | **0.29** | 2000 | 2000 | 2000 | **20.26 MB** | **0.08** |

200k lines (~13 MB) fits in memory many times over, so this suite mostly measures fixed costs; sections
2 and 3 are the ones that exercise external sorting.

## Trade-offs: when the string-based engine is the better choice

- **Simplicity.** `ExternalMergeSorter` is one file built from standard pieces (`StreamReader`,
  `Channel`, `PriorityQueue`) and is easier to review. `Utf8ExternalSorter` needs manual buffer
  management (cut points, carry-over, BOM, `\r\n`, buffer growth) and a hand-rolled heap, which is more
  code to get right, hence its larger set of edge-case tests.
- **Text semantics.** Byte order equals ordinal order for ASCII, which is what this task generates. For
  arbitrary Unicode text byte order is code-point order and can differ from UTF-16 ordinal for characters
  above U+FFFF, and neither engine does culture-aware sorting. A culture-aware requirement would favour the
  string-based design.
- **Small inputs.** Its single-chunk fast path writes no temp files at all.

## Known limitations

- `ExternalMergeSorter`: the single-pass merge holds every chunk file open (section 1). The fix is a
  bounded fan-in like `Utf8ExternalSorter`'s. It is deliberately left as-is here so the comparison shows
  both designs as written.
- `Utf8ExternalSorter`: a single line must fit in `Utf8SorterSettings.ChunkBufferBytes` (32 MB by
  default), otherwise it fails with a clear error. With very small chunks (section 3, 2,000 chunks) the
  per-file I/O buffers still cause noticeable Gen2 activity.

## How this was built (AI-assisted, review-driven)

Both engines were written with AI coding agents, in separate sessions. The second session reviewed the
first one's pull request by building it, running its tests and **measuring it at scale** rather than
reading the diff, which is how the open-file failure and the GC-bound reader were found. The review
also caught a regression in its own first draft: the initial `Utf8ExternalSorter` allocated full 32 MB
chunk buffers even for 10,000-line chunks (327 MB allocated in the 200k-line suite, against 83.5 MB for
`ExternalMergeSorter`). Buffers are now sized from `MaxLinesPerChunk` and grow only when lines are
longer, which brought it down to 20.26 MB. Every number in this document comes from a real run.

## Reproduce

```bash
# both engines on the same file
dotnet run -c Release --project src/StreamProfiling.Cli -- generate --output in.txt --lines 10000000 --seed 42
dotnet run -c Release --project src/StreamProfiling.Cli -- sort --input in.txt --output out-merge.txt --engine merge
dotnet run -c Release --project src/StreamProfiling.Cli -- sort --input in.txt --output out-utf8.txt --engine utf8

# open-file limit (Linux)
(ulimit -n 1024; dotnet run -c Release --project src/StreamProfiling.Cli -- sort --input in.txt --output out.txt --chunk-lines 200 --engine merge)

# BenchmarkDotNet
dotnet run -c Release --project benchmarks/StreamProfiling.Benchmarks -- --filter *EngineComparisonBenchmarks* --job short
dotnet run -c Release --project benchmarks/StreamProfiling.Benchmarks -- --filter *ExternalSortBenchmarks* --job short
```
