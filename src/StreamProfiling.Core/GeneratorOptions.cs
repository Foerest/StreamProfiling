namespace StreamProfiling.Core;

public sealed record GeneratorOptions
{
    public long LineCount { get; init; }

    public int MinNumber { get; init; }

    public int MaxNumberInclusive { get; init; } = 10_000;

    public int MinWordLength { get; init; } = 20;

    public int MaxWordLengthInclusive { get; init; } = 100;

    public int WordPoolSize { get; init; } = 50_000;

    public int? Seed { get; init; }

    public int IoBufferSizeBytes { get; init; } = 128 * 1024;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(LineCount);
        ArgumentOutOfRangeException.ThrowIfNegative(MinNumber);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxNumberInclusive, MinNumber);
        ArgumentOutOfRangeException.ThrowIfLessThan(MinWordLength, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxWordLengthInclusive, MinWordLength);
        ArgumentOutOfRangeException.ThrowIfLessThan(WordPoolSize, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(IoBufferSizeBytes, 4096);
    }
}
