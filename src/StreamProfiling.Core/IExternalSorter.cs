namespace StreamProfiling.Core;

public interface IExternalSorter
{
    Task SortAsync(
        string inputPath,
        string outputPath,
        ExternalSortOptions? options = null,
        CancellationToken cancellationToken = default);
}
