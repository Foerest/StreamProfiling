using System.Text;

namespace StreamProfiling.Core.Utf8;

/// <summary>
/// The <c>"&lt;Number&gt;. &lt;Word&gt;"</c> line format on raw UTF-8 bytes, so sorting never decodes
/// or allocates a string per line. Same ordering as <see cref="LineRecord"/> for ASCII input.
/// </summary>
internal static class Utf8LineFormat
{
    private const int MaxDigits = 9; // always fits in an int

    /// <summary>Parses the number in front of <c>". "</c>.</summary>
    /// <param name="line">One line without its terminator.</param>
    /// <param name="lineNumber">1-based position in the input for error messages; 0 if unknown.</param>
    /// <param name="wordStart">Index in <paramref name="line"/> where the word begins.</param>
    /// <exception cref="FormatException">The line is not <c>"&lt;Number&gt;. &lt;Word&gt;"</c>.</exception>
    public static int ParseNumber(ReadOnlySpan<byte> line, long lineNumber, out int wordStart)
    {
        int separator = line.IndexOf(". "u8);
        if (separator is <= 0 or > MaxDigits || separator + 2 >= line.Length)
        {
            throw Malformed(line, lineNumber);
        }

        int number = 0;
        foreach (byte digit in line[..separator])
        {
            if (!char.IsAsciiDigit((char)digit))
            {
                throw Malformed(line, lineNumber);
            }

            number = (number * 10) + (digit - '0');
        }

        wordStart = separator + 2;
        return number;
    }

    /// <summary>
    /// Word first (byte-wise: Unicode code point order for UTF-8, identical to ordinal for ASCII), then number.
    /// <see cref="MemoryExtensions.SequenceCompareTo{T}(ReadOnlySpan{T}, ReadOnlySpan{T})"/> is a vectorized memcmp.
    /// </summary>
    public static int Compare(ReadOnlySpan<byte> wordA, int numberA, ReadOnlySpan<byte> wordB, int numberB)
    {
        int byWord = wordA.SequenceCompareTo(wordB);
        return byWord != 0 ? byWord : numberA.CompareTo(numberB);
    }

    private static FormatException Malformed(ReadOnlySpan<byte> line, long lineNumber)
    {
        string sample = Encoding.UTF8.GetString(line[..Math.Min(line.Length, 60)]);
        string where = lineNumber > 0 ? $"Line {lineNumber}" : "Line";
        return new FormatException($"{where} is not in '<Number>. <Word>' format: '{sample}'.");
    }
}
