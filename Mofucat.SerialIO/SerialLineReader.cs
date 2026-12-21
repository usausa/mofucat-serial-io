namespace Mofucat.SerialIO;

using System.Buffers;
using System.IO.Ports;

public delegate void LineReceivedCallback(object sender, ReadOnlySpan<byte> line);

public delegate void BufferOverflowCallback(object sender, int discardedBytes);

public delegate void ErrorCallback(object sender, Exception exception);

#pragma warning disable CA1034
public sealed class SerialLineReader : IDisposable
{
#pragma warning disable CA1003
    public event LineReceivedCallback? LineReceived;

    public event BufferOverflowCallback? BufferOverflow;

    public event ErrorCallback? Error;
#pragma warning restore CA1003

    private const int StackAllocThreshold = 512;

    private readonly Lock sync = new();
    private readonly SerialPort serialPort;
    private readonly byte[] delimiter;
    private readonly int maxBufferSize;
    private readonly bool ownsSerialPort;

    private int disposed;

    private byte[] buffer;
    private int head;  // read position
    private int tail;  // write position
    private int count; // buffered data size
    private int search; // next search start position (relative to head)

    // ------------------------------------------------------------
    // Statics
    // ------------------------------------------------------------

    private long totalLinesReceived;
    private long totalBytesReceived;
    private long totalOverflowCount;
    private long totalBytesDiscarded;
    private long totalEmptyLinesSkipped;
    private long totalDiscardCount;
    private long totalReceiveErrors;
    private long totalCallbackErrors;
    private int peakBufferUsage;

    public long TotalLinesReceived
    {
        get
        {
            lock (sync)
            {
                return totalLinesReceived;
            }
        }
    }

    public long TotalBytesReceived
    {
        get
        {
            lock (sync)
            {
                return totalBytesReceived;
            }
        }
    }

    public long TotalOverflowCount
    {
        get
        {
            lock (sync)
            {
                return totalOverflowCount;
            }
        }
    }

    public long TotalBytesDiscarded
    {
        get
        {
            lock (sync)
            {
                return totalBytesDiscarded;
            }
        }
    }

    public long TotalEmptyLinesSkipped
    {
        get
        {
            lock (sync)
            {
                return totalEmptyLinesSkipped;
            }
        }
    }

    public long TotalDiscardCount
    {
        get
        {
            lock (sync)
            {
                return totalDiscardCount;
            }
        }
    }

    public int PeakBufferUsage
    {
        get
        {
            lock (sync)
            {
                return peakBufferUsage;
            }
        }
    }

    public int CurrentBufferUsage
    {
        get
        {
            lock (sync)
            {
                return count;
            }
        }
    }

    public long TotalReceiveErrors
    {
        get
        {
            lock (sync)
            {
                return totalReceiveErrors;
            }
        }
    }

    public long TotalCallbackErrors
    {
        get
        {
            lock (sync)
            {
                return totalCallbackErrors;
            }
        }
    }

    // ------------------------------------------------------------
    // Constructor
    // ------------------------------------------------------------

    public SerialLineReader(
        SerialPort serialPort,
        byte[]? delimiter = null,
        int maxBufferSize = 65536,
        bool ownsSerialPort = false)
    {
        this.serialPort = serialPort ?? throw new ArgumentNullException(nameof(serialPort));
        this.delimiter = delimiter ?? [(byte)'\n'];
        if (this.delimiter.Length == 0)
        {
            throw new ArgumentException("Delimiter cannot be empty", nameof(delimiter));
        }
        if (maxBufferSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBufferSize), maxBufferSize, "Buffer size must be positive");
        }
        if (maxBufferSize < this.delimiter.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBufferSize), maxBufferSize, "Buffer size must be greater than or equal to delimiter length");
        }
        this.maxBufferSize = maxBufferSize;
        this.ownsSerialPort = ownsSerialPort;
        buffer = ArrayPool<byte>.Shared.Rent(maxBufferSize);
        head = 0;
        tail = 0;
        count = 0;
        search = 0;

        serialPort.DataReceived += OnDataReceived;
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref disposed, 1, 0) == 0)
        {
            serialPort.DataReceived -= OnDataReceived;

            if (sync.IsHeldByCurrentThread)
            {
                head = 0;
                tail = 0;
                count = 0;
                search = 0;
            }
            else
            {
                lock (sync)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = null!;
                }
            }

            if (ownsSerialPort)
            {
                serialPort.Dispose();
            }
        }
    }

    // ------------------------------------------------------------
    // Discard
    // ------------------------------------------------------------

    public int DiscardBuffer()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);

            var discardedBytes = count;

            // Update statistics
            totalDiscardCount++;
            if (discardedBytes > 0)
            {
                totalBytesDiscarded += discardedBytes;
            }

            // Reset pointers
            head = 0;
            tail = 0;
            count = 0;
            search = 0;

            return discardedBytes;
        }
    }

    // ------------------------------------------------------------
    // Fire events
    // ------------------------------------------------------------

    private void RaiseLineReceived(ReadOnlySpan<byte> line)
    {
        var handler = LineReceived;
        if (handler is null)
        {
            return;
        }

#pragma warning disable CA1031
        try
        {
            handler.Invoke(this, line);
        }
        catch (Exception ex)
        {
            totalCallbackErrors++;
            RaiseError(ex);
        }
#pragma warning restore CA1031
    }

    private void RaiseBufferOverflow(int discardedBytes)
    {
        var handler = BufferOverflow;
        if (handler is null)
        {
            return;
        }

#pragma warning disable CA1031
        try
        {
            handler.Invoke(this, discardedBytes);
        }
        catch (Exception ex)
        {
            totalCallbackErrors++;
            RaiseError(ex);
        }
#pragma warning restore CA1031
    }

    private void RaiseError(Exception exception)
    {
        var handler = Error;
        if (handler is null)
        {
            return;
        }

#pragma warning disable CA1031
        try
        {
            handler.Invoke(this, exception);
        }
        catch
        {
            totalCallbackErrors++;
        }
#pragma warning restore CA1031
    }

    // ------------------------------------------------------------
    // Receive Handling
    // ------------------------------------------------------------

    private void OnDataReceived(object sender, SerialDataReceivedEventArgs e)
    {
        lock (sync)
        {
            if (disposed != 0)
            {
                return;
            }

            try
            {
                var bytesToRead = serialPort.BytesToRead;
                if (bytesToRead == 0)
                {
                    return;
                }

                // Write data to ring buffer
                WriteToRingBuffer(bytesToRead);

                // Parse lines
                ProcessLines();
            }
            catch (InvalidOperationException ex)
            {
                RaiseReceiveError(ex);
            }
            catch (OperationCanceledException ex)
            {
                RaiseReceiveError(ex);
            }
            catch (IOException ex)
            {
                RaiseReceiveError(ex);
            }
            catch (TimeoutException ex)
            {
                RaiseReceiveError(ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                RaiseReceiveError(ex);
            }
        }
    }

    private void RaiseReceiveError(Exception exception)
    {
        totalReceiveErrors++;
        RaiseError(exception);
    }

    private void WriteToRingBuffer(int bytesToRead)
    {
        var bytesToWrite = bytesToRead;

        if (bytesToWrite > maxBufferSize)
        {
            var discardedBytes = count;

            head = 0;
            tail = 0;
            count = 0;
            search = 0;

            // Drain the leading
            var skipRemaining = bytesToWrite - maxBufferSize;
            while (skipRemaining > 0)
            {
                var skipRead = serialPort.Read(buffer, 0, Math.Min(skipRemaining, maxBufferSize));
                if (skipRead == 0)
                {
                    break;
                }

                skipRemaining -= skipRead;
            }

            var drained = (bytesToWrite - maxBufferSize) - skipRemaining;
            discardedBytes += drained;
            bytesToWrite = maxBufferSize;

            // Update statistics
            totalOverflowCount++;
            totalBytesReceived += drained;
            totalBytesDiscarded += discardedBytes;

            // Raise overflow event
            RaiseBufferOverflow(discardedBytes);
            if (disposed != 0)
            {
                return;
            }
        }
        else
        {
            var availableSpace = maxBufferSize - count;

            // Discard old data if overflow
            if (bytesToWrite > availableSpace)
            {
                var discardedBytes = bytesToWrite - availableSpace;

                // Update statics
                totalOverflowCount++;
                totalBytesDiscarded += discardedBytes;

                // Discard old data
                head = (head + discardedBytes) % maxBufferSize;
                count -= discardedBytes;

                // Set search position
                search = Math.Max(0, search - discardedBytes);

                // Raise overflow event
                RaiseBufferOverflow(discardedBytes);
                if (disposed != 0)
                {
                    return;
                }
            }
        }

        // Read data from SerialPort into ring buffer
        var totalBytesRead = 0;
        while (totalBytesRead < bytesToWrite)
        {
            // Calculate contiguous space available at tail
            int contiguousSpace;
            if ((count == 0) || (tail >= head))
            {
                contiguousSpace = maxBufferSize - tail;
            }
            else
            {
                contiguousSpace = head - tail;
            }

            var chunkSize = Math.Min(bytesToWrite - totalBytesRead, contiguousSpace);
            if (chunkSize <= 0)
            {
                break;
            }

            // Read from SerialPort
            var bytesRead = serialPort.Read(buffer, tail, chunkSize);
            if (bytesRead == 0)
            {
                break;
            }

            // Update tail and count
            tail = (tail + bytesRead) % maxBufferSize;
            count += bytesRead;
            totalBytesRead += bytesRead;

            // Update statistics
            totalBytesReceived += bytesRead;
            if (count > peakBufferUsage)
            {
                peakBufferUsage = count;
            }
        }
    }

    private void ProcessLines()
    {
        while (count > 0)
        {
            // Find delimiter in ring buffer
            var delimiterIndex = FindDelimiterInRingBuffer();
            if (delimiterIndex == -1)
            {
                // Update search position for next time if not found
                search = Math.Max(0, count - delimiter.Length + 1);
                break;
            }

            // Move head past the delimiter
            var lineHead = head;
            var bytesToRemove = delimiterIndex + delimiter.Length;
            head = (head + bytesToRemove) % maxBufferSize;
            count -= bytesToRemove;

            // Reset search position
            search = 0;

            // Fire LineReceived event
            if (delimiterIndex > 0)
            {
                // Update statistics
                totalLinesReceived++;

                // Check if line is contiguous
                if (lineHead + delimiterIndex <= maxBufferSize)
                {
                    // Process contiguous line
                    RaiseLineReceived(buffer.AsSpan(lineHead, delimiterIndex));
                }
                else
                {
                    // Process ring-wrapped line
                    ProcessRingWrapLine(lineHead, delimiterIndex);
                }
            }
            else
            {
                // Empty line skipped
                totalEmptyLinesSkipped++;
            }
        }
    }

    private void ProcessRingWrapLine(int lineHead, int delimiterIndex)
    {
        // If the size is small, use stack allocation
        if (delimiterIndex <= StackAllocThreshold)
        {
            Span<byte> tempBuffer = stackalloc byte[delimiterIndex];
            CopyFromRingBuffer(lineHead, tempBuffer);
            RaiseLineReceived(tempBuffer);
        }
        else
        {
            // Use ArrayPool for larger sizes
            var tempBuffer = ArrayPool<byte>.Shared.Rent(delimiterIndex);
            try
            {
                CopyFromRingBuffer(lineHead, tempBuffer.AsSpan(0, delimiterIndex));
                ReadOnlySpan<byte> line = tempBuffer.AsSpan(0, delimiterIndex);
                RaiseLineReceived(line);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tempBuffer);
            }
        }
    }

    private int FindDelimiterInRingBuffer()
    {
        // Check if enough data to contain delimiter
        if (count < delimiter.Length)
        {
            return -1;
        }

        // Split ring buffer into 2
        var searchCount = count - search;
        var startAbs = (head + search) % maxBufferSize;

        // Single byte delimiter
        if (delimiter.Length == 1)
        {
            var delimiterByte = delimiter[0];

            var segment1Length = Math.Min(searchCount, maxBufferSize - startAbs);
            var idx = buffer.AsSpan(startAbs, segment1Length).IndexOf(delimiterByte);
            if (idx >= 0)
            {
                return search + idx;
            }

            var seg2Len = searchCount - segment1Length;
            if (seg2Len > 0)
            {
                var idx2 = buffer.AsSpan(0, seg2Len).IndexOf(delimiterByte);
                if (idx2 >= 0)
                {
                    return search + segment1Length + idx2;
                }
            }

            return -1;
        }

        // Multibyte delimiter
        var delimiterSpan = delimiter.AsSpan();
        var delimiterLen = delimiterSpan.Length;

        var mSeg1Len = Math.Min(searchCount, maxBufferSize - startAbs);
        var span1 = buffer.AsSpan(startAbs, mSeg1Len);

        if (mSeg1Len >= delimiterLen)
        {
            var idx = span1.IndexOf(delimiterSpan);
            if (idx >= 0)
            {
                return search + idx;
            }
        }

        var mSeg2Len = searchCount - mSeg1Len;
        if (mSeg2Len > 0)
        {
            var span2 = buffer.AsSpan(0, mSeg2Len);

            // Check wrap-boundary overlap
            var overlapStart = Math.Max(0, mSeg1Len - (delimiterLen - 1));
            var overlapEnd = Math.Min(mSeg1Len, searchCount - delimiterLen + 1);
            for (var i = overlapStart; i < overlapEnd; i++)
            {
                var found = true;
                for (var j = 0; j < delimiterLen; j++)
                {
                    var pos = i + j;
                    var b = pos < mSeg1Len ? span1[pos] : span2[pos - mSeg1Len];
                    if (b != delimiterSpan[j])
                    {
                        found = false;
                        break;
                    }
                }

                if (found)
                {
                    return search + i;
                }
            }

            if (mSeg2Len >= delimiterLen)
            {
                var idx2 = span2.IndexOf(delimiterSpan);
                if (idx2 >= 0)
                {
                    return search + mSeg1Len + idx2;
                }
            }
        }

        return -1;
    }

    private void CopyFromRingBuffer(int start, Span<byte> destination)
    {
        // Copy data from ring buffer to destination span
        var sourceIndex = start;
        var destinationIndex = 0;

        var remaining = destination.Length;
        while (remaining > 0)
        {
            var contiguousLength = Math.Min(remaining, maxBufferSize - sourceIndex);
            buffer.AsSpan(sourceIndex, contiguousLength).CopyTo(destination.Slice(destinationIndex, contiguousLength));

            sourceIndex = (sourceIndex + contiguousLength) % maxBufferSize;
            destinationIndex += contiguousLength;
            remaining -= contiguousLength;
        }
    }

    // ------------------------------------------------------------
    // Statics
    // ------------------------------------------------------------

#pragma warning disable CA1024
    public Statistics GetStatistics()
    {
        lock (sync)
        {
            return new Statistics
            {
                TotalLinesReceived = totalLinesReceived,
                TotalBytesReceived = totalBytesReceived,
                TotalOverflowCount = totalOverflowCount,
                TotalBytesDiscarded = totalBytesDiscarded,
                TotalEmptyLinesSkipped = totalEmptyLinesSkipped,
                TotalDiscardCount = totalDiscardCount,
                TotalReceiveErrors = totalReceiveErrors,
                TotalCallbackErrors = totalCallbackErrors,
                PeakBufferUsage = peakBufferUsage,
                CurrentBufferUsage = count
            };
        }
    }
#pragma warning restore CA1024

    public readonly record struct Statistics
    {
        public long TotalLinesReceived { get; init; }

        public long TotalBytesReceived { get; init; }

        public long TotalOverflowCount { get; init; }

        public long TotalBytesDiscarded { get; init; }

        public long TotalEmptyLinesSkipped { get; init; }

        public long TotalDiscardCount { get; init; }

        public long TotalReceiveErrors { get; init; }

        public long TotalCallbackErrors { get; init; }

        public int PeakBufferUsage { get; init; }

        public int CurrentBufferUsage { get; init; }
    }
}
#pragma warning restore CA1034
