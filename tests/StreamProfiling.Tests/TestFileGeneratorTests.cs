using StreamProfiling.Core;

namespace StreamProfiling.Tests;

public sealed class TestFileGeneratorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sp-gen-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateAsync_writes_empty_file_for_zero_lines()
    {
        string path = Path.Combine(_tempDir, "empty.txt");

        await TestFileGenerator.GenerateAsync(path, new GeneratorOptions { LineCount = 0, Seed = 1 }, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(path));
        Assert.Equal(0, new FileInfo(path).Length);
    }

    [Fact]
    public async Task GenerateAsync_writes_exact_line_count_and_valid_bounds()
    {
        string path = Path.Combine(_tempDir, "sample.txt");
        var options = new GeneratorOptions
        {
            LineCount = 5_000,
            MinNumber = 0,
            MaxNumberInclusive = 10_000,
            MinWordLength = 20,
            MaxWordLengthInclusive = 100,
            WordPoolSize = 500,
            Seed = 42,
        };

        await TestFileGenerator.GenerateAsync(path, options, TestContext.Current.CancellationToken);

        string[] lines = await File.ReadAllLinesAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal(5_000, lines.Length);

        bool sawLower = false;
        bool sawUpper = false;

        foreach (string line in lines)
        {
            var record = new LineRecord(line);
            Assert.InRange(record.Number, 0, 10_000);
            Assert.InRange(record.Word.Length, 20, 100);

            foreach (char c in record.Word)
            {
                if (c is >= 'a' and <= 'z')
                {
                    sawLower = true;
                }
                else if (c is >= 'A' and <= 'Z')
                {
                    sawUpper = true;
                }
                else
                {
                    Assert.Fail($"Unexpected character '{c}' in generated word.");
                }
            }
        }

        Assert.True(sawLower);
        Assert.True(sawUpper);
    }

    [Fact]
    public async Task GenerateAsync_includes_upper_bound_values()
    {
        string path = Path.Combine(_tempDir, "inclusive.txt");
        var options = new GeneratorOptions
        {
            LineCount = 500,
            MinNumber = 0,
            MaxNumberInclusive = 1,
            MinWordLength = 2,
            MaxWordLengthInclusive = 3,
            WordPoolSize = 100,
            Seed = 7,
        };

        await TestFileGenerator.GenerateAsync(path, options, TestContext.Current.CancellationToken);

        LineRecord[] records = (await File.ReadAllLinesAsync(path, TestContext.Current.CancellationToken))
            .Select(l => new LineRecord(l))
            .ToArray();

        Assert.Contains(records, r => r.Number == 0);
        Assert.Contains(records, r => r.Number == 1);
        Assert.Contains(records, r => r.Word.Length == 2);
        Assert.Contains(records, r => r.Word.Length == 3);
    }

    [Fact]
    public async Task GenerateAsync_is_deterministic_when_seed_is_provided()
    {
        string pathA = Path.Combine(_tempDir, "a.txt");
        string pathB = Path.Combine(_tempDir, "b.txt");
        var options = new GeneratorOptions { LineCount = 500, WordPoolSize = 100, Seed = 99 };

        await TestFileGenerator.GenerateAsync(pathA, options, TestContext.Current.CancellationToken);
        await TestFileGenerator.GenerateAsync(pathB, options, TestContext.Current.CancellationToken);

        Assert.Equal(
            await File.ReadAllBytesAsync(pathA, TestContext.Current.CancellationToken),
            await File.ReadAllBytesAsync(pathB, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(-1, 0, 10, 1, 5, 10)]
    [InlineData(10, 5, 2, 1, 5, 10)]
    [InlineData(10, 0, 10, 0, 5, 10)]
    [InlineData(10, 0, 10, 10, 5, 10)]
    [InlineData(10, 0, 10, 1, 5, 0)]
    public void GeneratorOptions_Validate_rejects_invalid_bounds(
        long lineCount,
        int minNumber,
        int maxNumber,
        int minWordLength,
        int maxWordLength,
        int wordPoolSize)
    {
        var options = new GeneratorOptions
        {
            LineCount = lineCount,
            MinNumber = minNumber,
            MaxNumberInclusive = maxNumber,
            MinWordLength = minWordLength,
            MaxWordLengthInclusive = maxWordLength,
            WordPoolSize = wordPoolSize,
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => options.Validate());
    }
}
