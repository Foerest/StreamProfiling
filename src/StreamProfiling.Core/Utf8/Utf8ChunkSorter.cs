namespace StreamProfiling.Core.Utf8;

/// <summary>
/// Sorts one chunk of raw input bytes and writes it as a sorted run.
/// Lines are offsets into the chunk buffer, never strings.
/// </summary>
internal static class Utf8ChunkSorter
{
    /// <summary>One line inside the chunk buffer. <see cref="End"/> excludes the line terminator.</summary>
    internal readonly record struct Entry(int LineStart, int WordStart, int End, int Number);

    /// <param name="buffer">Chunk data; contains only complete lines.</param>
    /// <param name="length">Number of valid bytes in <paramref name="buffer"/>.</param>
    /// <param name="firstLineNumber">Input line number of the first line, for error messages.</param>
    /// <param name="entries">Reusable scratch array; grown when too small.</param>
    public static void SortAndWrite(
        byte[] buffer, int length, long firstLineNumber, ref Entry[] entries, string path, int ioBufferSize)
    {
        int count = IndexLines(buffer.AsSpan(0, length), firstLineNumber, ref entries);
        Array.Sort(entries, 0, count, new EntryComparer(buffer));

        using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, ioBufferSize);
        for (int i = 0; i < count; i++)
        {
            Entry entry = entries[i];
            output.Write(buffer, entry.LineStart, entry.End - entry.LineStart);
            output.WriteByte((byte)'\n');
        }
    }

    private static int IndexLines(ReadOnlySpan<byte> data, long lineNumber, ref Entry[] entries)
    {
        int count = 0;
        int position = 0;
        while (position < data.Length)
        {
            int newline = data[position..].IndexOf((byte)'\n');
            int end = newline < 0 ? data.Length : position + newline;
            int next = newline < 0 ? data.Length : end + 1;
            if (end > position && data[end - 1] == (byte)'\r')
            {
                end--;
            }

            int number = Utf8LineFormat.ParseNumber(data[position..end], lineNumber, out int wordStart);
            if (count == entries.Length)
            {
                Array.Resize(ref entries, Math.Max(1024, entries.Length * 2));
            }

            entries[count++] = new Entry(position, position + wordStart, end, number);
            position = next;
            lineNumber++;
        }

        return count;
    }

    private sealed class EntryComparer(byte[] buffer) : IComparer<Entry>
    {
        public int Compare(Entry x, Entry y) =>
            Utf8LineFormat.Compare(
                buffer.AsSpan(x.WordStart, x.End - x.WordStart), x.Number,
                buffer.AsSpan(y.WordStart, y.End - y.WordStart), y.Number);
    }
}
