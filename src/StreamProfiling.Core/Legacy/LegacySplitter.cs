using System.Text;

namespace StreamProfiling.Core.Legacy;

internal static class LegacySplitter
{
    internal static async Task RunWithTempDirectoryAsync(
        string inputPath,
        string outputPath,
        ExternalSortOptions? options,
        Func<string[], string, CancellationToken, Task> sortChunksAndMergeAsync,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        options ??= new ExternalSortOptions();
        options.Validate();

        string? outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        string tempDirectory = Path.Combine(
            options.WorkingDirectory ?? Path.GetTempPath(),
            $"stream-legacy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string[] chunkPaths = SplitFile(inputPath, tempDirectory, options.MaxLinesPerChunk, cancellationToken);
            if (chunkPaths.Length == 0)
            {
                await File.WriteAllTextAsync(outputPath, string.Empty, new UTF8Encoding(false), cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            await sortChunksAndMergeAsync(chunkPaths, outputPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!options.KeepIntermediateFiles && Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    private static string[] SplitFile(
        string inputPath,
        string tempDirectory,
        int partSize,
        CancellationToken cancellationToken)
    {
        var list = new List<string>();
        using var reader = new StreamReader(inputPath);
        int partNumber = 0;

        while (!reader.EndOfStream)
        {
            cancellationToken.ThrowIfCancellationRequested();
            partNumber++;
            string partFileName = Path.Combine(tempDirectory, $"{partNumber}.txt");

            using var writer = new StreamWriter(partFileName);
            int written = 0;
            for (int i = 0; i < partSize && !reader.EndOfStream; i++)
            {
                string? line = reader.ReadLine();
                if (line is null)
                {
                    break;
                }

                writer.WriteLine(line);
                written++;
            }

            if (written > 0)
            {
                list.Add(partFileName);
            }
        }

        return [.. list];
    }
}
