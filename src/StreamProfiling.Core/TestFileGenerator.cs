using System.Globalization;
using System.Text;

namespace StreamProfiling.Core;

public static class TestFileGenerator
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    public static async Task GenerateAsync(
        string outputPath,
        GeneratorOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        string? directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

#pragma warning disable CA5394 // Synthetic benchmark test data; cryptographic randomness is unnecessary.
        Random rng = options.Seed.HasValue ? new Random(options.Seed.Value) : Random.Shared;
        string[] wordPool = BuildWordPool(rng, options);

        await using var stream = new FileStream(
            outputPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            options.IoBufferSizeBytes);
        await using var writer = new StreamWriter(
            stream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            options.IoBufferSizeBytes);

        // Max 11 chars for int + ". " (2 chars) + MaxWordLengthInclusive.
        char[] lineBuffer = new char[13 + options.MaxWordLengthInclusive];
        int numberUpperExclusive = options.MaxNumberInclusive == int.MaxValue
            ? int.MaxValue
            : options.MaxNumberInclusive + 1;

        for (long i = 0; i < options.LineCount; i++)
        {
            if ((i & 0x3FF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int number = rng.Next(options.MinNumber, numberUpperExclusive);
            string word = wordPool[rng.Next(0, wordPool.Length)];

            if (!number.TryFormat(lineBuffer, out int numberLength, provider: CultureInfo.InvariantCulture))
            {
                throw new InvalidOperationException("Failed to format line number into buffer.");
            }

            lineBuffer[numberLength] = '.';
            lineBuffer[numberLength + 1] = ' ';
            word.CopyTo(lineBuffer.AsSpan(numberLength + 2));

            int totalLength = numberLength + 2 + word.Length;
            writer.WriteLine(lineBuffer.AsSpan(0, totalLength));
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore CA5394
    }

    private static string[] BuildWordPool(Random rng, GeneratorOptions options)
    {
#pragma warning disable CA5394 // Synthetic benchmark test data; cryptographic randomness is unnecessary.
        var words = new string[options.WordPoolSize];
        int maxLengthExclusive = options.MaxWordLengthInclusive == int.MaxValue
            ? int.MaxValue
            : options.MaxWordLengthInclusive + 1;

        for (int i = 0; i < words.Length; i++)
        {
            int length = rng.Next(options.MinWordLength, maxLengthExclusive);
            words[i] = string.Create(length, rng, static (span, random) =>
            {
                for (int j = 0; j < span.Length; j++)
                {
                    span[j] = Alphabet[random.Next(0, Alphabet.Length)];
                }
            });
        }

        return words;
#pragma warning restore CA5394
    }
}
