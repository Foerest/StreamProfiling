using System.Text;
using StreamProfiling.Core;
using StreamProfiling.Core.Utf8;

namespace StreamProfiling.Tests;

public sealed class Utf8ExternalSorterTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sp-utf8-tests-{Guid.NewGuid():N}");

    public Utf8ExternalSorterTests()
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

    [Theory]
    [InlineData(1_000_000, 4, 128)] // whole input in one chunk
    [InlineData(500, 1, 128)]       // several runs, sequential
    [InlineData(500, 4, 128)]       // several runs, parallel
    [InlineData(37, 4, 2)]          // many runs, fan-in 2: several merge passes
    public async Task SortAsync_produces_the_same_lines_as_ExternalMergeSorter(int maxLinesPerChunk, int parallelism, int fanIn)
    {
        string input = await GenerateAsync("parity.txt", lineCount: 5_000, seed: 777);
        string expected = Path.Combine(_tempDir, "expected.txt");
        string actual = Path.Combine(_tempDir, "actual.txt");
        var options = new ExternalSortOptions
        {
            MaxLinesPerChunk = maxLinesPerChunk,
            MaxDegreeOfParallelism = parallelism,
            WorkingDirectory = _tempDir,
        };

        await new ExternalMergeSorter().SortAsync(input, expected, options, Ct);
        await new Utf8ExternalSorter(new Utf8SorterSettings { MergeFanIn = fanIn }).SortAsync(input, actual, options, Ct);

        // Compare lines, not bytes: ExternalMergeSorter writes Environment.NewLine, Utf8ExternalSorter always '\n'.
        Assert.Equal(await File.ReadAllLinesAsync(expected, Ct), await File.ReadAllLinesAsync(actual, Ct));
    }

    [Fact]
    public async Task SortAsync_merges_more_runs_than_the_fan_in_in_several_passes_and_cleans_up()
    {
        // 300 runs with a fan-in of 4 -> 75 -> 19 -> 5 -> 2 -> 1. With a single-pass merge this shape
        // needs one open file per run: at 200 GB that is tens of thousands of handles.
        string input = await GenerateAsync("many-runs.txt", lineCount: 3_000, seed: 9);
        string output = Path.Combine(_tempDir, "many-runs.sorted.txt");
        string workDir = Directory.CreateDirectory(Path.Combine(_tempDir, "work-many")).FullName;
        var options = new ExternalSortOptions { MaxLinesPerChunk = 10, MaxDegreeOfParallelism = 4, WorkingDirectory = workDir };

        await new Utf8ExternalSorter(new Utf8SorterSettings { MergeFanIn = 4 }).SortAsync(input, output, options, Ct);

        string[] inputLines = await File.ReadAllLinesAsync(input, Ct);
        string[] sorted = await File.ReadAllLinesAsync(output, Ct);
        Assert.Equal(inputLines.Order(StringComparer.Ordinal), sorted.Order(StringComparer.Ordinal)); // same multiset
        for (int i = 1; i < sorted.Length; i++)
        {
            Assert.True(new LineRecord(sorted[i - 1]).CompareTo(new LineRecord(sorted[i])) <= 0, $"Out of order at {i}.");
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(workDir));
    }

    [Theory]
    [InlineData("10. Banana\r\n2. Apple\r\n")]   // Windows line endings
    [InlineData("10. Banana\n2. Apple")]         // no newline at the end
    [InlineData("﻿10. Banana\n2. Apple\n")] // UTF-8 byte order mark
    public async Task SortAsync_normalises_input_quirks(string content)
    {
        string input = Path.Combine(_tempDir, "quirks.txt");
        string output = Path.Combine(_tempDir, "quirks.sorted.txt");
        await File.WriteAllTextAsync(input, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), Ct);

        await new Utf8ExternalSorter().SortAsync(input, output, cancellationToken: Ct);

        Assert.Equal("2. Apple\n10. Banana\n", await File.ReadAllTextAsync(output, Ct));
    }

    [Fact]
    public async Task SortAsync_handles_empty_input()
    {
        string input = Path.Combine(_tempDir, "empty.txt");
        string output = Path.Combine(_tempDir, "empty.sorted.txt");
        await File.WriteAllTextAsync(input, string.Empty, Ct);

        await new Utf8ExternalSorter().SortAsync(input, output, cancellationToken: Ct);

        Assert.Equal(0, new FileInfo(output).Length);
    }

    [Fact]
    public async Task SortAsync_reports_the_input_line_number_of_a_malformed_line_in_a_later_chunk()
    {
        string input = await GenerateAsync("bad.txt", lineCount: 500, seed: 2);
        await File.AppendAllTextAsync(input, "oops\n", Ct);
        string workDir = Directory.CreateDirectory(Path.Combine(_tempDir, "work-bad")).FullName;
        var options = new ExternalSortOptions { MaxLinesPerChunk = 64, WorkingDirectory = workDir };

        var error = await Assert.ThrowsAsync<FormatException>(
            () => new Utf8ExternalSorter().SortAsync(input, Path.Combine(_tempDir, "bad.out"), options, Ct));

        Assert.StartsWith("Line 501 ", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(workDir));
    }

    [Fact]
    public async Task SortAsync_rejects_a_line_longer_than_the_chunk_buffer_with_a_clear_error()
    {
        string input = Path.Combine(_tempDir, "long.txt");
        await File.WriteAllTextAsync(input, "1. " + new string('A', 2_000) + "\n2. B\n", Ct);

        var error = await Assert.ThrowsAsync<FormatException>(
            () => new Utf8ExternalSorter(new Utf8SorterSettings { ChunkBufferBytes = 1_024 })
                .SortAsync(input, Path.Combine(_tempDir, "long.out"), cancellationToken: Ct));

        Assert.Contains("longer than the chunk buffer", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SortAsync_cleans_up_temp_directory_when_cancelled_mid_sort()
    {
        string input = await GenerateAsync("cancel.txt", lineCount: 5_000, seed: 55);
        string workDir = Directory.CreateDirectory(Path.Combine(_tempDir, "work-cancel")).FullName;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        int runsWritten = 0;
        var sorter = new Utf8ExternalSorter(settings: null, onRunWritten: () =>
        {
            if (Interlocked.Increment(ref runsWritten) >= 2)
            {
                cts.Cancel();
            }
        });
        var options = new ExternalSortOptions { MaxLinesPerChunk = 500, MaxDegreeOfParallelism = 1, WorkingDirectory = workDir };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sorter.SortAsync(input, Path.Combine(_tempDir, "cancel.out"), options, cts.Token));

        Assert.True(runsWritten >= 2);
        Assert.Empty(Directory.EnumerateFileSystemEntries(workDir));
    }

    [Theory]
    [InlineData("1. A\n2. B\n3. C\n", 2, false, 10, 2)] // stops after maxLines
    [InlineData("1. A\n2. B\n3. C", 5, true, 14, 3)]    // unterminated last line at end of input
    [InlineData("1. A\n2. B\n3. C", 5, false, 10, 2)]   // unterminated last line, more input may follow
    [InlineData("1. AAAA", 5, false, 0, 0)]             // no complete line yet
    public void FindCut_hands_over_only_complete_lines(string data, int maxLines, bool endOfInput, int expectedCut, int expectedLines)
    {
        int cut = Utf8ExternalSorter.FindCut(Encoding.ASCII.GetBytes(data), maxLines, endOfInput, out int lines);

        Assert.Equal(expectedCut, cut);
        Assert.Equal(expectedLines, lines);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no number")]
    [InlineData(". word")]
    [InlineData("12 word")]
    [InlineData("-5. word")]
    [InlineData("1a. word")]
    [InlineData("7. ")]
    public void Utf8LineFormat_rejects_the_same_malformed_lines_as_LineRecord(string raw)
    {
        Assert.ThrowsAny<FormatException>(() => new LineRecord(raw));
        Assert.Throws<FormatException>(() => Utf8LineFormat.ParseNumber(Encoding.UTF8.GetBytes(raw), 1, out _));
    }

    [Fact]
    public async Task Utf8LineFormat_orders_generated_lines_exactly_like_LineRecord()
    {
        string input = await GenerateAsync("compare.txt", lineCount: 2_000, seed: 3);
        string[] lines = await File.ReadAllLinesAsync(input, Ct);
        var random = new Random(1);

        for (int i = 0; i < 5_000; i++)
        {
            string a = lines[random.Next(lines.Length)];
            string b = lines[random.Next(lines.Length)];
            byte[] bytesA = Encoding.UTF8.GetBytes(a);
            byte[] bytesB = Encoding.UTF8.GetBytes(b);
            int numberA = Utf8LineFormat.ParseNumber(bytesA, 1, out int wordA);
            int numberB = Utf8LineFormat.ParseNumber(bytesB, 1, out int wordB);

            int expected = Math.Sign(new LineRecord(a).CompareTo(new LineRecord(b)));
            int actual = Math.Sign(Utf8LineFormat.Compare(bytesA.AsSpan(wordA), numberA, bytesB.AsSpan(wordB), numberB));
            Assert.True(expected == actual, $"'{a}' vs '{b}': LineRecord {expected}, Utf8LineFormat {actual}.");
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<string> GenerateAsync(string name, long lineCount, int seed)
    {
        string path = Path.Combine(_tempDir, name);
        await TestFileGenerator.GenerateAsync(
            path,
            new GeneratorOptions { LineCount = lineCount, WordPoolSize = 300, Seed = seed },
            Ct);
        return path;
    }
}
