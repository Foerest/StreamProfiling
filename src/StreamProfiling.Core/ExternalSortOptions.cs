namespace StreamProfiling.Core;

public sealed record ExternalSortOptions
{
    public int MaxLinesPerChunk { get; init; } = 100_000;

    public int MaxDegreeOfParallelism { get; init; } = Math.Max(1, Environment.ProcessorCount / 2);

    public int IoBufferSizeBytes { get; init; } = 128 * 1024;

    public string? WorkingDirectory { get; init; }

    public bool KeepIntermediateFiles { get; init; }

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxLinesPerChunk, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxDegreeOfParallelism, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(IoBufferSizeBytes, 4096);
    }
}
