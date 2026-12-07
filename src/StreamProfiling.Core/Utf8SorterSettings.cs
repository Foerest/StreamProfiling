namespace StreamProfiling.Core;

/// <summary>
/// Settings specific to <see cref="Utf8ExternalSorter"/>. Shared settings (chunk lines, parallelism,
/// working directory) come from <see cref="ExternalSortOptions"/> like for every <see cref="IExternalSorter"/>.
/// </summary>
public sealed record Utf8SorterSettings
{
    /// <summary>
    /// Size of each reusable chunk buffer. A chunk ends at <see cref="ExternalSortOptions.MaxLinesPerChunk"/>
    /// lines or when this buffer is full, whichever comes first. Peak memory is about
    /// <c>ChunkBufferBytes * 1.25 * (MaxDegreeOfParallelism + 1)</c>.
    /// </summary>
    public int ChunkBufferBytes { get; init; } = 32 * 1024 * 1024;

    /// <summary>
    /// Most sorted runs merged in one pass. More runs than this are merged in several passes,
    /// which keeps open file handles and merge buffers bounded however large the input is.
    /// </summary>
    public int MergeFanIn { get; init; } = 128;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ChunkBufferBytes, 256);
        ArgumentOutOfRangeException.ThrowIfLessThan(MergeFanIn, 2);
    }
}
