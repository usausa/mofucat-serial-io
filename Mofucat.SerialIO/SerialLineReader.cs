namespace Mofucat.SerialIO;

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

    private readonly Lock sync = new();
    private readonly SerialPort serialPort;
    private readonly LineBuffer lineBuffer;
    private readonly bool ownsSerialPort;

    private int disposed;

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
                return lineBuffer.Count;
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
        delimiter ??= [(byte)'\n'];
        if (delimiter.Length == 0)
        {
            throw new ArgumentException("Delimiter cannot be empty", nameof(delimiter));
        }
        if (maxBufferSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBufferSize), maxBufferSize, "Buffer size must be positive");
        }
        if (maxBufferSize < delimiter.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBufferSize), maxBufferSize, "Buffer size must be greater than or equal to delimiter length");
        }
        this.ownsSerialPort = ownsSerialPort;
        lineBuffer = new LineBuffer(delimiter, maxBufferSize);

        serialPort.DataReceived += OnDataReceived;
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref disposed, 1, 0) == 0)
        {
            serialPort.DataReceived -= OnDataReceived;

            if (sync.IsHeldByCurrentThread)
            {
                lineBuffer.Clear();
            }
            else
            {
                lock (sync)
                {
                    lineBuffer.Dispose();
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

            var discardedBytes = lineBuffer.Count;

            // Update statistics
            totalDiscardCount++;
            if (discardedBytes > 0)
            {
                totalBytesDiscarded += discardedBytes;
            }

            lineBuffer.Clear();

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
                ReceiveLines();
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

    private void ReceiveLines()
    {
        var remaining = serialPort.BytesToRead;
        while (remaining > 0)
        {
            var space = lineBuffer.FreeSpace;
            var bytesRead = serialPort.Read(space.Array, space.Offset, Math.Min(remaining, space.Count));
            if (bytesRead == 0)
            {
                return;
            }

            lineBuffer.Advance(bytesRead);
            totalBytesReceived += bytesRead;
            peakBufferUsage = Math.Max(peakBufferUsage, lineBuffer.Count);

            ProcessLines();

            remaining -= bytesRead;
            if ((remaining == 0) || (disposed != 0))
            {
                return;
            }

            remaining = Math.Min(remaining, serialPort.BytesToRead);
        }
    }

    private void ProcessLines()
    {
        while (true)
        {
            var result = lineBuffer.Read(out var bytes);
            if (result == LineReadResult.None)
            {
                return;
            }

            if (result == LineReadResult.Overflow)
            {
                totalOverflowCount++;
                totalBytesDiscarded += bytes.Length;
                RaiseBufferOverflow(bytes.Length);
            }
            else if (bytes.Length > 0)
            {
                totalLinesReceived++;
                RaiseLineReceived(bytes);
            }
            else
            {
                totalEmptyLinesSkipped++;
            }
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
                CurrentBufferUsage = lineBuffer.Count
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
