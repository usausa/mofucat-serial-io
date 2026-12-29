namespace Mofucat.SerialIO;

using System.Buffers;

internal sealed class LineBuffer : IDisposable
{
    private readonly byte[] delimiter;
    private readonly int capacity;

    private byte[] buffer;
    private int head;
    private int tail;
    private int search;
    private bool skipping;

    public int Count => tail - head;

    public ArraySegment<byte> FreeSpace => new(buffer, tail, capacity - tail);

    public LineBuffer(byte[] delimiter, int capacity)
    {
        this.delimiter = delimiter;
        this.capacity = capacity;
        buffer = ArrayPool<byte>.Shared.Rent(capacity);
    }

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = [];
        Clear();
    }

    public void Clear()
    {
        head = 0;
        tail = 0;
        search = 0;
        skipping = false;
    }

    public void Advance(int size)
    {
        tail += size;
    }

    public LineReadResult Read(out ReadOnlySpan<byte> bytes)
    {
        while (true)
        {
            var index = buffer.AsSpan(search, tail - search).IndexOf(delimiter);
            if (index < 0)
            {
                break;
            }

            var end = search + index;
            bytes = buffer.AsSpan(head, end - head);
            head = end + delimiter.Length;
            search = head;

            if (!skipping)
            {
                return LineReadResult.Line;
            }

            skipping = false;
            if (bytes.Length > 0)
            {
                return LineReadResult.Overflow;
            }
        }

        if (Count == capacity)
        {
            bytes = buffer.AsSpan(head, capacity - delimiter.Length + 1);
            head += bytes.Length;
            search = head;
            skipping = true;
            return LineReadResult.Overflow;
        }

        if (head > 0)
        {
            buffer.AsSpan(head, Count).CopyTo(buffer);
            tail -= head;
            head = 0;
        }

        search = Math.Max(0, tail - delimiter.Length + 1);
        bytes = default;
        return LineReadResult.None;
    }
}
