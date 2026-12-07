using System.Globalization;

namespace StreamProfiling.Core;

/// <summary>
/// Zero-copy value-type representation of a sortable <c>&lt;Number&gt;. &lt;Word&gt;</c> line.
/// </summary>
public readonly record struct LineRecord : IComparable<LineRecord>
{
    private readonly int _separatorIndex;

    public LineRecord(string rawLine)
    {
        ArgumentNullException.ThrowIfNull(rawLine);

        int separatorIndex = rawLine.IndexOf(". ", StringComparison.Ordinal);
        if (separatorIndex < 1 || separatorIndex + 2 >= rawLine.Length)
        {
            throw new FormatException($"Line is not in '<Number>. <Word>' format: '{rawLine}'.");
        }

        Number = int.Parse(rawLine.AsSpan(0, separatorIndex), NumberStyles.None, CultureInfo.InvariantCulture);
        _separatorIndex = separatorIndex;
        RawLine = rawLine;
    }

    public string RawLine { get; }

    public int Number { get; }

    public ReadOnlySpan<char> Word => RawLine is null
        ? ReadOnlySpan<char>.Empty
        : RawLine.AsSpan(_separatorIndex + 2);

    public int CompareTo(LineRecord other)
    {
        int wordComparison = Word.CompareTo(other.Word, StringComparison.Ordinal);
        return wordComparison != 0
            ? wordComparison
            : Number.CompareTo(other.Number);
    }

    public static bool operator <(LineRecord left, LineRecord right) => left.CompareTo(right) < 0;

    public static bool operator <=(LineRecord left, LineRecord right) => left.CompareTo(right) <= 0;

    public static bool operator >(LineRecord left, LineRecord right) => left.CompareTo(right) > 0;

    public static bool operator >=(LineRecord left, LineRecord right) => left.CompareTo(right) >= 0;
}
