namespace StreamProfiling.Core.Utf8;

/// <summary>k-way merge of sorted run files, on raw bytes.</summary>
internal static class Utf8RunMerger
{
    public static void Merge(IReadOnlyList<string> runs, string outputPath, int bufferSize, CancellationToken ct)
    {
        // Share the buffer budget between the k readers so a wide merge doesn't use k full buffers.
        int readerBuffer = Math.Max(64 * 1024, bufferSize / Math.Max(1, runs.Count / 4));
        var readers = new RunReader[runs.Count];
        try
        {
            for (int i = 0; i < runs.Count; i++)
            {
                readers[i] = new RunReader(runs[i], readerBuffer);
            }

            var heap = new MergeHeap(readers);
            using var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize);
            long written = 0;
            while (heap.TryPeek(out int run))
            {
                RunReader reader = readers[run];
                output.Write(reader.Line);
                output.WriteByte((byte)'\n');

                if (reader.MoveNext())
                {
                    heap.TopChanged();
                }
                else
                {
                    heap.RemoveTop();
                }

                if ((++written & 0xFFFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }
            }
        }
        finally
        {
            foreach (RunReader? reader in readers)
            {
                reader?.Dispose();
            }
        }
    }

    /// <summary>Reads a run file line by line; the current line stays valid until the next <see cref="MoveNext"/>.</summary>
    internal sealed class RunReader : IDisposable
    {
        private readonly FileStream _stream;
        private byte[] _buffer;
        private int _position;
        private int _end;
        private bool _eof;
        private int _lineStart;
        private int _lineEnd;
        private int _wordStart;

        public RunReader(string path, int bufferSize)
        {
            _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.SequentialScan);
            _buffer = new byte[bufferSize];
        }

        public ReadOnlySpan<byte> Line => _buffer.AsSpan(_lineStart, _lineEnd - _lineStart);

        public ReadOnlySpan<byte> Word => _buffer.AsSpan(_wordStart, _lineEnd - _wordStart);

        public int Number { get; private set; }

        public bool MoveNext()
        {
            while (true)
            {
                int newline = _buffer.AsSpan(_position, _end - _position).IndexOf((byte)'\n');
                if (newline >= 0)
                {
                    SetLine(_position, _position + newline);
                    _position += newline + 1;
                    return true;
                }

                if (_eof)
                {
                    if (_position == _end)
                    {
                        return false;
                    }

                    SetLine(_position, _end);
                    _position = _end;
                    return true;
                }

                Refill();
            }
        }

        public void Dispose() => _stream.Dispose();

        private void SetLine(int start, int end)
        {
            _lineStart = start;
            _lineEnd = end;
            // Runs are written by Utf8ChunkSorter, so every line has already been validated.
            Number = Utf8LineFormat.ParseNumber(_buffer.AsSpan(start, end - start), lineNumber: 0, out int wordOffset);
            _wordStart = start + wordOffset;
        }

        private void Refill()
        {
            int remaining = _end - _position;
            if (remaining == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }

            Buffer.BlockCopy(_buffer, _position, _buffer, 0, remaining);
            _position = 0;
            _end = remaining;

            int read = _stream.Read(_buffer, _end, _buffer.Length - _end);
            _end += read;
            _eof = read == 0;
        }
    }

    /// <summary>
    /// Binary min-heap of run indices keyed by each run's current line. Hand-rolled instead of
    /// <see cref="PriorityQueue{TElement, TPriority}"/> because the key lives in the reader and changes
    /// in place: after the top run advances, one sift-down restores the order.
    /// </summary>
    internal sealed class MergeHeap
    {
        private readonly RunReader[] _runs;
        private readonly int[] _heap;
        private int _count;

        public MergeHeap(RunReader[] runs)
        {
            _runs = runs;
            _heap = new int[runs.Length];
            for (int i = 0; i < runs.Length; i++)
            {
                if (runs[i].MoveNext())
                {
                    _heap[_count] = i;
                    SiftUp(_count++);
                }
            }
        }

        public bool TryPeek(out int run)
        {
            run = _count > 0 ? _heap[0] : -1;
            return _count > 0;
        }

        /// <summary>Call after the top run moved to its next line.</summary>
        public void TopChanged() => SiftDown(0);

        public void RemoveTop()
        {
            _heap[0] = _heap[--_count];
            SiftDown(0);
        }

        private bool Less(int a, int b)
        {
            RunReader x = _runs[a];
            RunReader y = _runs[b];
            return Utf8LineFormat.Compare(x.Word, x.Number, y.Word, y.Number) < 0;
        }

        private void SiftUp(int index)
        {
            while (index > 0)
            {
                int parent = (index - 1) / 2;
                if (!Less(_heap[index], _heap[parent]))
                {
                    return;
                }

                (_heap[index], _heap[parent]) = (_heap[parent], _heap[index]);
                index = parent;
            }
        }

        private void SiftDown(int index)
        {
            while (true)
            {
                int smallest = index;
                int left = (2 * index) + 1;
                int right = left + 1;
                if (left < _count && Less(_heap[left], _heap[smallest]))
                {
                    smallest = left;
                }

                if (right < _count && Less(_heap[right], _heap[smallest]))
                {
                    smallest = right;
                }

                if (smallest == index)
                {
                    return;
                }

                (_heap[index], _heap[smallest]) = (_heap[smallest], _heap[index]);
                index = smallest;
            }
        }
    }
}
