// ReSharper disable AccessToDisposedClosure
// ReSharper disable StringLiteralTypo
// ReSharper disable CommentTypo
namespace Mofucat.SerialIO;

using System.IO.Ports;
using System.Reflection;
using System.Text;

public sealed class SerialLineReaderTests
{
    private const int WaitTimeout = 5000;
    private const int SendWait = 100;
    private const int WaitValueTimeout = 5000;

    private static readonly string ReceivePort = Environment.GetEnvironmentVariable("SERIALIO_TEST_RECV") ?? "COM7";
    private static readonly string SendPort = Environment.GetEnvironmentVariable("SERIALIO_TEST_SEND") ?? "COM8";

    public SerialLineReaderTests()
    {
        var ports = SerialPort.GetPortNames();
        Assert.SkipUnless(
            ports.Contains(ReceivePort, StringComparer.OrdinalIgnoreCase) && ports.Contains(SendPort, StringComparer.OrdinalIgnoreCase),
            $"Serial port pair is not found. receive=[{ReceivePort}], send=[{SendPort}]");
    }

    // ------------------------------------------------------------
    // Helper
    // ------------------------------------------------------------

    private static bool WaitForStats(SerialLineReader reader, Func<SerialLineReader.Statistics, bool> predicate)
    {
        var endTime = DateTime.UtcNow.AddMilliseconds(WaitValueTimeout);
        while (DateTime.UtcNow < endTime)
        {
            if (predicate(reader.GetStatistics()))
            {
                return true;
            }
            Thread.Sleep(10);
        }

        return false;
    }

    // ------------------------------------------------------------
    // Tests
    // ------------------------------------------------------------

    [Fact]
    public void TestNormalReceive()
    {
        // Normal receive rest

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 100);

        var list = new List<string>();
        using var event1 = new ManualResetEventSlim(false);
        using var event2 = new ManualResetEventSlim(false);
        ManualResetEventSlim?[] events = [event1, event2];
        var receivedCount = 0;

        reader.LineReceived += (_, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);
            events[receivedCount]?.Set();
            receivedCount++;
        };

        receivePort.Open();
        sendPort.Open();

        // Start Test

        // 1st data send
        sendPort.Write("Hello\n");
        event1.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken);

        // 2nd data send
        sendPort.Write("World\n");
        event2.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken);

        sendPort.Close();

        // Assert

        // Assert received data
        Assert.Equal(2, list.Count);
        Assert.Equal("Hello", list[0]);
        Assert.Equal("World", list[1]);

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(2, stats.TotalLinesReceived); // 2 lines received
        Assert.Equal(12, stats.TotalBytesReceived); // "Hello\n" + "World\n" = 12
        Assert.Equal(0, stats.TotalOverflowCount); // No overflow
        Assert.Equal(0, stats.TotalEmptyLinesSkipped); // No empty lines
    }

    [Fact]
    public void TestBufferOverflow()
    {
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 10);

        var list = new List<string>();
        var discarded = new List<int>();
        using var lineEvent = new ManualResetEventSlim(false);

        reader.LineReceived += (_, lineBytes) =>
        {
            list.Add(Encoding.UTF8.GetString(lineBytes));
            lineEvent.Set();
        };
        reader.BufferOverflow += (_, discardedBytes) =>
        {
            discarded.Add(discardedBytes);
        };

        receivePort.Open();
        sendPort.Open();

        sendPort.Write("ABCDEFGHIJKLMNO\nOK\n");
        Assert.True(lineEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken));

        sendPort.Close();

        Assert.Equal(["OK"], list);
        Assert.Equal([10, 5], discarded);

        var stats = reader.GetStatistics();
        Assert.Equal(1, stats.TotalLinesReceived);
        Assert.Equal(19, stats.TotalBytesReceived);
        Assert.Equal(2, stats.TotalOverflowCount);
        Assert.Equal(15, stats.TotalBytesDiscarded);
    }

    [Fact]
    public void TestBurstShortLines()
    {
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 10);

        var list = new List<string>();
        reader.LineReceived += (_, lineBytes) => list.Add(Encoding.UTF8.GetString(lineBytes));

        receivePort.ReceivedBytesThreshold = 24;
        receivePort.Open();
        sendPort.Open();

        sendPort.Write("L01\nL02\nL03\nL04\nL05\nL06\n");
        Assert.True(WaitForStats(reader, static x => x.TotalLinesReceived >= 6));

        sendPort.Close();

        Assert.Equal(["L01", "L02", "L03", "L04", "L05", "L06"], list);

        var stats = reader.GetStatistics();
        Assert.Equal(24, stats.TotalBytesReceived);
        Assert.Equal(0, stats.TotalOverflowCount);
        Assert.Equal(0, stats.TotalBytesDiscarded);
    }

    [Fact]
    public void TestEmptyLines()
    {
        // Empty line handling test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        var list = new List<string>();
        using var event2 = new ManualResetEventSlim(false);
        ManualResetEventSlim?[] events = [null, event2];
        var receivedCount = 0;

        reader.LineReceived += (_, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);
            events[receivedCount]?.Set();
            receivedCount++;
        };

        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Send data with empty line
        sendPort.Write("Before\n\nAfter\n");
        event2.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken);

        sendPort.Close();

        // Assert

        // Assert received data (empty line should be skipped)
        Assert.Equal(2, list.Count);
        Assert.Equal("Before", list[0]);
        Assert.Equal("After", list[1]);

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(2, stats.TotalLinesReceived);
        Assert.Equal(1, stats.TotalEmptyLinesSkipped);
    }

    [Fact]
    public void TestStatistics()
    {
        // Statistics verification test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);

        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 20);

        using var event3 = new ManualResetEventSlim(false);
        ManualResetEventSlim?[] events = [null, null, event3];
        var receivedCount = 0;

        reader.LineReceived += (_, _) =>
        {
            events[receivedCount]?.Set();
            receivedCount++;
        };

        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Send various data patterns
        sendPort.Write("Line1\n");
        Thread.Sleep(SendWait);
        sendPort.Write("\n");
        Thread.Sleep(SendWait);
        sendPort.Write("Line2\n");
        Thread.Sleep(SendWait);
        sendPort.Write("VERYLONGDATAAAAAAAAAAAAAAAAAA\n");
        Thread.Sleep(SendWait);
        sendPort.Write("Line3\n");

        event3.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken);

        sendPort.Close();

        // Assert

        // Assert statistics
        var stats = reader.GetStatistics();

        Assert.True(stats.TotalLinesReceived >= 3);
        Assert.True(stats.TotalBytesReceived > 0);
        Assert.True(stats.TotalOverflowCount >= 1);
        Assert.True(stats.TotalBytesDiscarded > 0);
        Assert.True(stats.TotalEmptyLinesSkipped >= 1);
    }

    [Fact]
    public void TestDiscardBufferBasic()
    {
        // Basic buffer discard test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        var list = new List<string>();
        using var lineEvent = new ManualResetEventSlim(false);

        reader.LineReceived += (_, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);
            lineEvent.Set();
        };

        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Send partial data
        sendPort.Write("PartialData");
        Thread.Sleep(100);

        // Discard buffer
        var discarded = reader.DiscardBuffer();
        Assert.Equal(11, discarded);
        Assert.Equal(0, reader.CurrentBufferUsage);

        // Send new complete line
        sendPort.Write("NewLine\n");
        lineEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken);

        sendPort.Close();

        // Assert

        // Assert received data (only new line)
        Assert.Single(list);
        Assert.Equal("NewLine", list[0]);

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(1, stats.TotalLinesReceived);
        Assert.Equal(1, stats.TotalDiscardCount);
        Assert.Equal(11, stats.TotalBytesDiscarded);
    }

    [Fact]
    public void TestDiscardBufferEmpty()
    {
        // Empty buffer discard test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Discard empty buffer
        var discarded = reader.DiscardBuffer();

        sendPort.Close();

        // Assert

        // Assert nothing discarded
        Assert.Equal(0, discarded);
        Assert.Equal(0, reader.CurrentBufferUsage);

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(1, stats.TotalDiscardCount);
        Assert.Equal(0, stats.TotalBytesDiscarded);
    }

    [Fact]
    public void TestDiscardBufferWithRingWrap()
    {
        // Buffer discard with ring wrap test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 20);

        var list = new List<string>();
        using var event3 = new ManualResetEventSlim(false);
        ManualResetEventSlim?[] events = [null, null, event3];
        var receivedCount = 0;

        reader.LineReceived += (_, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);
            events[receivedCount]?.Set();
            receivedCount++;
        };

        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Create ring wrap condition
        sendPort.Write("First\n");
        Thread.Sleep(SendWait);
        sendPort.Write("Second\n");
        Thread.Sleep(SendWait);

        // Send partial data
        sendPort.Write("PartialThird");
        Thread.Sleep(100);

        // Discard buffer
        var discarded = reader.DiscardBuffer();
        Assert.Equal(12, discarded);

        // Send new data
        sendPort.Write("NewData\n");
        event3.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken);

        sendPort.Close();

        // Assert

        // Assert received data
        Assert.Equal(3, list.Count);
        Assert.Equal("First", list[0]);
        Assert.Equal("Second", list[1]);
        Assert.Equal("NewData", list[2]);

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(3, stats.TotalLinesReceived);
        Assert.Equal(1, stats.TotalDiscardCount);
        Assert.Equal(12, stats.TotalBytesDiscarded);
    }

    [Fact]
    public void TestDiscardBufferStatistics()
    {
        // Discard buffer statistics test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 30);

        using var lineEvent = new ManualResetEventSlim(false);
        ManualResetEventSlim?[] events = [lineEvent];
        var receivedCount = 0;

        reader.LineReceived += (_, _) =>
        {
            events[receivedCount]?.Set();
            receivedCount++;
        };

        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Multiple discard operations with varying data sizes
        sendPort.Write("Data1");
        Thread.Sleep(SendWait);
        var d1 = reader.DiscardBuffer();

        sendPort.Write("Data2Data2");
        Thread.Sleep(SendWait);
        var d2 = reader.DiscardBuffer();

        sendPort.Write("Data3Data3Data3");
        Thread.Sleep(SendWait);
        var d3 = reader.DiscardBuffer();

        // Send final complete line
        sendPort.Write("FinalLine\n");
        lineEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken);

        sendPort.Close();

        // Assert

        // Assert discard amounts
        Assert.Equal(5, d1);
        Assert.Equal(10, d2);
        Assert.Equal(15, d3);

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(3, stats.TotalDiscardCount);
        Assert.Equal(30, stats.TotalBytesDiscarded);
        Assert.Equal(1, stats.TotalLinesReceived);
    }

    [Fact]
    public void TestDiscardBufferAfterPartialData()
    {
        // Buffer discard after partial data reception test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        var list = new List<string>();
        using var lineEvent = new ManualResetEventSlim(false);
        ManualResetEventSlim?[] events = [lineEvent];
        var receivedCount = 0;

        reader.LineReceived += (_, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);
            events[receivedCount]?.Set();
            receivedCount++;
        };

        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Send partial data in multiple chunks
        sendPort.Write("Part");
        Thread.Sleep(SendWait);
        sendPort.Write("ial");
        Thread.Sleep(SendWait);
        sendPort.Write("Data");
        Thread.Sleep(SendWait);

        // Discard accumulated partial data
        var discarded = reader.DiscardBuffer();
        Assert.Equal(11, discarded);

        // Send complete line
        sendPort.Write("CompleteLine\n");
        lineEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken);

        sendPort.Close();

        // Assert

        // Assert received data
        Assert.Single(list);
        Assert.Equal("CompleteLine", list[0]);

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(1, stats.TotalLinesReceived);
    }

    [Fact]
    public void TestDiscardBufferMultipleDiscards()
    {
        // Multiple consecutive discards test
        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);

        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Multiple discards on empty buffer
        var d1 = reader.DiscardBuffer();
        var d2 = reader.DiscardBuffer();
        var d3 = reader.DiscardBuffer();

        Assert.Equal(0, d1);
        Assert.Equal(0, d2);
        Assert.Equal(0, d3);

        // Send data and discard multiple times
        sendPort.Write("Test");
        Thread.Sleep(SendWait);
        var d4 = reader.DiscardBuffer();
        var d5 = reader.DiscardBuffer();

        Assert.Equal(4, d4);
        Assert.Equal(0, d5);

        sendPort.Close();

        // Assert

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(5, stats.TotalDiscardCount);
        Assert.Equal(4, stats.TotalBytesDiscarded);
    }

    [Fact]
    public void TestDiscardBufferDuringReceive()
    {
        // Buffer discard during reception test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        var list = new List<string>();
        using var event3 = new ManualResetEventSlim(false);
        ManualResetEventSlim?[] events = [null, null, event3];
        var receivedCount = 0;
        var shouldDiscard = false;

        reader.LineReceived += (_, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);

            if (line.Contains("ERROR", StringComparison.Ordinal))
            {
                shouldDiscard = true;
            }

            events[receivedCount]?.Set();
            receivedCount++;
        };

        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Send normal data
        sendPort.Write("NormalLine\n");
        Thread.Sleep(SendWait);

        // Send error line
        sendPort.Write("ERROR_LINE\n");
        Thread.Sleep(SendWait);

        // Discard buffer after error
        if (shouldDiscard)
        {
            sendPort.Write("PartialAfterError");
            Thread.Sleep(SendWait);

            var discarded = reader.DiscardBuffer();
            Assert.Equal(17, discarded);
        }

        // Send recovery line
        sendPort.Write("RecoveryLine\n");
        event3.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken);

        sendPort.Close();

        // Assert

        // Assert received data
        Assert.Equal(3, list.Count);
        Assert.Equal("NormalLine", list[0]);
        Assert.Equal("ERROR_LINE", list[1]);
        Assert.Equal("RecoveryLine", list[2]);

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(3, stats.TotalLinesReceived);
    }

    [Fact]
    public void TestDiscardBufferWithPeakUsage()
    {
        // Buffer discard with peak usage tracking test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        using var lineEvent = new ManualResetEventSlim(false);
        ManualResetEventSlim?[] events = [lineEvent];
        var receivedCount = 0;

        reader.LineReceived += (_, _) =>
        {
            events[receivedCount]?.Set();
            receivedCount++;
        };

        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Send large data to establish peak
        var largeData = new string('X', 40);
        sendPort.Write(largeData);
        Thread.Sleep(SendWait);

        // Verify current and peak usage
        var stats1 = reader.GetStatistics();
        Assert.Equal(40, stats1.CurrentBufferUsage);
        Assert.Equal(40, stats1.PeakBufferUsage);

        // Discard buffer
        var discarded = reader.DiscardBuffer();
        Assert.Equal(40, discarded);

        // Verify peak persists after discard
        var stats2 = reader.GetStatistics();
        Assert.Equal(0, stats2.CurrentBufferUsage);
        Assert.Equal(40, stats2.PeakBufferUsage);

        // Send small data
        sendPort.Write("Small\n");
        lineEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken);

        // Verify peak still maintained
        var stats3 = reader.GetStatistics();
        Assert.Equal(40, stats3.PeakBufferUsage);

        sendPort.Close();
    }

    [Fact]
    public void TestDiscardBufferInHandler()
    {
        // Buffer discard from the line handler test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        var list = new List<string>();
        using var lineEvent = new ManualResetEventSlim(false);
        var discarded = -1;

        reader.LineReceived += (_, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);

            if (line == "RESET")
            {
                discarded = reader.DiscardBuffer();
            }

            if (line == "0123456789")
            {
                lineEvent.Set();
            }
        };

        receivePort.ReceivedBytesThreshold = 11;
        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Send lines and partial data at once
        sendPort.Write("A\nRESET\nB\nC");
        Assert.True(WaitForStats(reader, static x => x.TotalBytesReceived >= 11));

        // Verify buffer after discard
        Assert.Equal(3, discarded);
        Assert.Equal(0, reader.CurrentBufferUsage);

        // Send next line
        sendPort.Write("0123456789\n");
        lineEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken);

        sendPort.Close();

        // Assert

        // Assert received data
        Assert.Equal(3, list.Count);
        Assert.Equal("A", list[0]);
        Assert.Equal("RESET", list[1]);
        Assert.Equal("0123456789", list[2]);

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(3, stats.TotalLinesReceived);
        Assert.Equal(1, stats.TotalDiscardCount);
        Assert.Equal(3, stats.TotalBytesDiscarded);
        Assert.Equal(0, stats.CurrentBufferUsage);
    }

    [Fact]
    public void TestBurstDouble()
    {
        // Burst 2x: maxBufferSize=16, threshold=32
        // junk16 (no delimiter) + "abc\ndefgh\nijklm\n" (16 bytes) = 32 bytes total
        // Expected: lines=["defgh","ijklm"], received=32, discarded=19, overflow=2, lines=2

        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 16);

        var lines = new List<string>();
        reader.LineReceived += (_, lineBytes) =>
        {
            lines.Add(Encoding.UTF8.GetString(lineBytes));
        };

        receivePort.ReceivedBytesThreshold = 32;
        receivePort.Open();
        sendPort.Open();

        // Send exactly 32 bytes in one write: 16 junk (no delimiter) + 16 bytes with delimiters
        var junk16 = "ABCDEFGHIJKLMNOP"; // 16 bytes, no '\n'
        var tail16 = "abc\ndefgh\nijklm\n"; // 16 bytes
        Assert.Equal(16, Encoding.UTF8.GetByteCount(junk16));
        Assert.Equal(16, Encoding.UTF8.GetByteCount(tail16));
        sendPort.Write(junk16 + tail16);

        // Wait until TotalBytesReceived == 32
        Assert.True(WaitForStats(reader, s => s.TotalBytesReceived >= 32));

        sendPort.Close();

        var stats = reader.GetStatistics();
        Assert.Equal(32, stats.TotalBytesReceived);
        Assert.Equal(19, stats.TotalBytesDiscarded);
        Assert.Equal(2, stats.TotalOverflowCount);
        Assert.Equal(2, stats.TotalLinesReceived);
        Assert.Equal(0, stats.CurrentBufferUsage);
        Assert.Equal(["defgh", "ijklm"], lines);
    }

    [Fact]
    public void TestBurstTwoPointFive()
    {
        // Burst 2.5x: maxBufferSize=16, threshold=40
        // junk24 (no delimiter) + "abc\ndefgh\nijklm\n" (16 bytes) = 40 bytes total
        // Expected: discarded=27, received=40, lines same as above

        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 16);

        var lines = new List<string>();
        reader.LineReceived += (_, lineBytes) =>
        {
            lines.Add(Encoding.UTF8.GetString(lineBytes));
        };

        receivePort.ReceivedBytesThreshold = 40;
        receivePort.Open();
        sendPort.Open();

        // Send exactly 40 bytes: 24 junk + 16 bytes with delimiters
        var junk24 = "ABCDEFGHIJKLMNOPQRSTUVWX"; // 24 bytes, no '\n'
        var tail16 = "abc\ndefgh\nijklm\n"; // 16 bytes
        Assert.Equal(24, Encoding.UTF8.GetByteCount(junk24));
        Assert.Equal(16, Encoding.UTF8.GetByteCount(tail16));
        sendPort.Write(junk24 + tail16);

        Assert.True(WaitForStats(reader, s => s.TotalBytesReceived >= 40));

        sendPort.Close();

        var stats = reader.GetStatistics();
        Assert.Equal(40, stats.TotalBytesReceived);
        Assert.Equal(27, stats.TotalBytesDiscarded);
        Assert.Equal(2, stats.TotalOverflowCount);
        Assert.Equal(2, stats.TotalLinesReceived);
        Assert.Equal(0, stats.CurrentBufferUsage);
        Assert.Equal(["defgh", "ijklm"], lines);
    }

    [Fact]
    public void TestBurstWithExistingData()
    {
        // Burst with pre-existing data: maxBufferSize=16
        // Phase1: threshold=1, send 10 bytes junk (no delimiter), wait for buffer usage==10
        // Phase2: threshold=40, send 40 bytes (junk24 + "xy\nhello\nworlds\n")
        // Expected: discarded=36 (10 existing + 24 junk + "xy"), received=50, lines=["hello","worlds"], overflow=3

        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 16);

        var lines = new List<string>();
        reader.LineReceived += (_, lineBytes) =>
        {
            lines.Add(Encoding.UTF8.GetString(lineBytes));
        };

        receivePort.ReceivedBytesThreshold = 1;
        receivePort.Open();
        sendPort.Open();

        // Phase 1: send 10 bytes junk, wait for it to be buffered
        var junk10 = "ABCDEFGHIJ"; // 10 bytes, no '\n'
        Assert.Equal(10, Encoding.UTF8.GetByteCount(junk10));
        sendPort.Write(junk10);

        // Wait until CurrentBufferUsage == 10
        Assert.True(WaitForStats(reader, s => s.CurrentBufferUsage == 10));

        // Phase 2: switch threshold and send 40 bytes
        receivePort.ReceivedBytesThreshold = 40;
        var junk24 = "ABCDEFGHIJKLMNOPQRSTUVWX"; // 24 bytes, no '\n'
        var tail16 = "xy\nhello\nworlds\n";         // 16 bytes
        Assert.Equal(24, Encoding.UTF8.GetByteCount(junk24));
        Assert.Equal(16, Encoding.UTF8.GetByteCount(tail16));
        sendPort.Write(junk24 + tail16);

        // Wait until TotalBytesReceived == 50
        Assert.True(WaitForStats(reader, s => s.TotalBytesReceived >= 50));

        sendPort.Close();

        var stats = reader.GetStatistics();
        Assert.Equal(50, stats.TotalBytesReceived);
        Assert.Equal(36, stats.TotalBytesDiscarded);
        Assert.Equal(3, stats.TotalOverflowCount);
        Assert.Equal(2, stats.TotalLinesReceived);
        Assert.Equal(0, stats.CurrentBufferUsage);
        Assert.Equal(["hello", "worlds"], lines);
    }

    [Fact]
    public void TestDisposeRace()
    {
        // Dispose race: loop ~20 times, send while disposing — must not crash

        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);

        receivePort.Open();
        sendPort.Open();

        // Fixed jitter sequence (0..4 ms) to avoid CA5394 (no security requirement here)
        int[] jitterMs = [0, 1, 2, 3, 4, 0, 2, 1, 3, 4, 0, 1, 2, 3, 4, 0, 2, 1, 3, 4];

        for (var i = 0; i < 20; i++)
        {
            var reader = new SerialLineReader(
                receivePort,
                delimiter: [(byte)'\n'],
                maxBufferSize: 64);

            // Send in background while we sleep briefly then dispose
            var sendThread = new Thread(() =>
            {
                try
                {
                    for (var j = 0; j < 10; j++)
                    {
                        sendPort.Write("HELLO\n");
                    }
                }
                catch (InvalidOperationException)
                {
                    // port closed during send is acceptable
                }
            });

            sendThread.Start();

            // Fixed tiny sleep before dispose
            Thread.Sleep(jitterMs[i]);

            reader.Dispose();
            sendThread.Join(500);
        }

        sendPort.Close();
        receivePort.Close();

        // If we get here without crash/hang, test passes
        Assert.True(true);
    }

    [Fact]
    public void TestDisposeInHandler()
    {
        // Dispose from the line handler test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        var list = new List<string>();
        using var disposedEvent = new ManualResetEventSlim(false);
        var copied = Array.Empty<byte>();

        reader.LineReceived += (sender, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);

            if (line == "QUIT")
            {
                ((SerialLineReader)sender).Dispose();
                copied = lineBytes.ToArray();
                disposedEvent.Set();
            }
        };

        receivePort.ReceivedBytesThreshold = 9;
        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Send lines at once
        sendPort.Write("A\nQUIT\nB\n");
        Assert.True(disposedEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken));
        Thread.Sleep(SendWait);

        sendPort.Close();

        // Assert

        // Assert received data
        Assert.Equal(2, list.Count);
        Assert.Equal("A", list[0]);
        Assert.Equal("QUIT", list[1]);
        Assert.Equal("QUIT"u8.ToArray(), copied);

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(2, stats.TotalLinesReceived);
        Assert.Equal(0, stats.TotalReceiveErrors);
        Assert.Equal(0, stats.CurrentBufferUsage);
    }

    [Fact]
    public void TestDisposeInHandlerWithOwnsSerialPort()
    {
        // Dispose from the line handler with ownsSerialPort test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50,
            ownsSerialPort: true);

        var list = new List<string>();
        using var disposedEvent = new ManualResetEventSlim(false);

        reader.LineReceived += (sender, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);

            if (line == "QUIT")
            {
                ((SerialLineReader)sender).Dispose();
                disposedEvent.Set();
            }
        };

        receivePort.ReceivedBytesThreshold = 9;
        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Send lines at once
        sendPort.Write("A\nQUIT\nB\n");
        Assert.True(disposedEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken));
        Thread.Sleep(SendWait);

        sendPort.Close();

        // Assert

        // Assert port closed by the reader
        Assert.False(receivePort.IsOpen);

        // Assert received data
        Assert.Equal(2, list.Count);
        Assert.Equal("A", list[0]);
        Assert.Equal("QUIT", list[1]);

        // Assert statistics
        Assert.Equal(0, reader.TotalReceiveErrors);
    }

    [Fact]
    public void TestDisposeInBufferOverflowHandler()
    {
        // Dispose from the buffer overflow handler test

        // Setup
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 10);

        var lineCount = 0;
        var overflowBytes = 0;
        using var overflowEvent = new ManualResetEventSlim(false);

        reader.LineReceived += (_, _) =>
        {
            lineCount++;
        };
        reader.BufferOverflow += (sender, discardedBytes) =>
        {
            overflowBytes = discardedBytes;
            ((SerialLineReader)sender).Dispose();
            overflowEvent.Set();
        };

        receivePort.ReceivedBytesThreshold = 16;
        receivePort.Open();
        sendPort.Open();

        // Start Test

        // Send data larger than the buffer at once
        sendPort.Write("0123456789ABCDE\n");
        Assert.True(overflowEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken));
        Thread.Sleep(SendWait);

        sendPort.Close();

        // Assert

        // Assert no line after dispose
        Assert.Equal(10, overflowBytes);
        Assert.Equal(0, lineCount);

        // Assert statistics
        var stats = reader.GetStatistics();
        Assert.Equal(1, stats.TotalOverflowCount);
        Assert.Equal(10, stats.TotalBytesReceived);
        Assert.Equal(0, stats.TotalReceiveErrors);
        Assert.Equal(0, stats.CurrentBufferUsage);
    }

    [Fact]
    public void TestClosedPortHandlerError()
    {
        // Fire OnDataReceived on a reader whose port is closed — expect no exception leak,
        // TotalReceiveErrors should become 1.

        using var receivePort = new SerialPort(ReceivePort, 9600);
        // Do NOT open the port — reading BytesToRead on a closed port throws InvalidOperationException
        var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 64);

        // Build SerialDataReceivedEventArgs via non-public constructor
        var args = Activator.CreateInstance(
            typeof(SerialDataReceivedEventArgs),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: [SerialData.Chars],
            culture: null)!;

        // Invoke the private handler via reflection — must not throw
        var method = typeof(SerialLineReader).GetMethod(
            "OnDataReceived",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        method.Invoke(reader, [reader, args]);

        Assert.Equal(1, reader.TotalReceiveErrors);

        reader.Dispose();
    }

    [Fact]
    public void TestErrorOnLineReceivedException()
    {
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        var thrown = new InvalidOperationException("Line handler error");
        var list = new List<string>();
        var errors = new List<Exception>();
        object? errorSender = null;
        var callbackErrorsInHandler = -1L;
        using var lineEvent = new ManualResetEventSlim(false);

        reader.LineReceived += (_, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);

            if (line == "ERROR")
            {
                throw thrown;
            }

            if (line == "NEXT")
            {
                lineEvent.Set();
            }
        };
        reader.Error += (sender, exception) =>
        {
            errors.Add(exception);
            errorSender = sender;
            callbackErrorsInHandler = ((SerialLineReader)sender).TotalCallbackErrors;
        };

        receivePort.Open();
        sendPort.Open();

        sendPort.Write("ERROR\nNEXT\n");
        Assert.True(lineEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken));

        sendPort.Close();

        Assert.Equal(2, list.Count);
        Assert.Equal("ERROR", list[0]);
        Assert.Equal("NEXT", list[1]);
        Assert.Single(errors);
        Assert.Same(thrown, errors[0]);
        Assert.Same(reader, errorSender);
        Assert.Equal(1, callbackErrorsInHandler);

        var stats = reader.GetStatistics();
        Assert.Equal(2, stats.TotalLinesReceived);
        Assert.Equal(1, stats.TotalCallbackErrors);
        Assert.Equal(0, stats.TotalReceiveErrors);
    }

    [Fact]
    public void TestErrorOnBufferOverflowException()
    {
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 10);

        var thrown = new InvalidOperationException("Overflow handler error");
        var list = new List<string>();
        var errors = new List<Exception>();
        using var lineEvent = new ManualResetEventSlim(false);

        reader.LineReceived += (_, lineBytes) =>
        {
            list.Add(Encoding.UTF8.GetString(lineBytes));
            lineEvent.Set();
        };
        reader.BufferOverflow += (_, _) => throw thrown;
        reader.Error += (_, exception) =>
        {
            errors.Add(exception);
        };

        receivePort.ReceivedBytesThreshold = 19;
        receivePort.Open();
        sendPort.Open();

        sendPort.Write("0123456789ABCDE\nOK\n");
        Assert.True(lineEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken));

        sendPort.Close();

        Assert.Equal(["OK"], list);
        Assert.Equal([thrown, thrown], errors);

        var stats = reader.GetStatistics();
        Assert.Equal(2, stats.TotalOverflowCount);
        Assert.Equal(2, stats.TotalCallbackErrors);
        Assert.Equal(0, stats.TotalReceiveErrors);
    }

    [Fact]
    public void TestErrorOnReceiveError()
    {
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 10);

        var errors = new List<Exception>();
        var receiveErrorsInHandler = -1L;
        using var errorEvent = new ManualResetEventSlim(false);

        reader.BufferOverflow += (_, _) =>
        {
            receivePort.Close();
        };
        reader.Error += (sender, exception) =>
        {
            errors.Add(exception);
            receiveErrorsInHandler = ((SerialLineReader)sender).TotalReceiveErrors;
            errorEvent.Set();
        };

        receivePort.ReceivedBytesThreshold = 16;
        receivePort.Open();
        sendPort.Open();

        sendPort.Write("0123456789ABCDE\n");
        Assert.True(errorEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken));
        Thread.Sleep(SendWait);

        sendPort.Close();

        Assert.Single(errors);
        Assert.IsType<InvalidOperationException>(errors[0]);
        Assert.Equal(1, receiveErrorsInHandler);
        Assert.False(receivePort.IsOpen);

        var stats = reader.GetStatistics();
        Assert.Equal(1, stats.TotalReceiveErrors);
        Assert.Equal(0, stats.TotalCallbackErrors);
        Assert.Equal(0, stats.TotalLinesReceived);
    }

    [Fact]
    public void TestDiscardInBufferInHandler()
    {
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 10);

        var list = new List<string>();
        var errors = new List<Exception>();

        reader.LineReceived += (_, lineBytes) =>
        {
            list.Add(Encoding.UTF8.GetString(lineBytes));
            if (list.Count == 1)
            {
                receivePort.DiscardInBuffer();
            }
        };
        reader.Error += (_, exception) =>
        {
            errors.Add(exception);
        };

        receivePort.ReadTimeout = 100;
        receivePort.ReceivedBytesThreshold = 24;
        receivePort.Open();
        sendPort.Open();

        sendPort.Write("L01\nL02\n3\nL04\nL05\nL0006\n");
        Assert.True(WaitForStats(reader, static x => x.TotalLinesReceived >= 3));

        receivePort.ReceivedBytesThreshold = 1;
        sendPort.Write("OK\n");
        Assert.True(WaitForStats(reader, static x => x.TotalLinesReceived >= 4));

        sendPort.Close();

        Assert.Equal(["L01", "L02", "3", "OK"], list);
        Assert.Empty(errors);
    }

    [Fact]
    public void TestCloseInHandler()
    {
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        var list = new List<string>();
        var errors = new List<Exception>();

        reader.LineReceived += (_, lineBytes) =>
        {
            list.Add(Encoding.UTF8.GetString(lineBytes));
            receivePort.Close();
        };
        reader.Error += (_, exception) =>
        {
            errors.Add(exception);
        };

        receivePort.ReceivedBytesThreshold = 4;
        receivePort.Open();
        sendPort.Open();

        sendPort.Write("A\nB\n");
        Assert.True(WaitForStats(reader, static x => x.TotalLinesReceived >= 2));

        sendPort.Close();

        Assert.Equal(["A", "B"], list);
        Assert.Empty(errors);
        Assert.False(receivePort.IsOpen);
    }

    [Theory]
    [InlineData(false, "halfB")]
    [InlineData(true, "B")]
    public void TestReopen(bool discard, string expected)
    {
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        var list = new List<string>();
        reader.LineReceived += (_, lineBytes) => list.Add(Encoding.UTF8.GetString(lineBytes));

        receivePort.Open();
        sendPort.Open();

        sendPort.Write("A\nhalf");
        Assert.True(WaitForStats(reader, static x => x.CurrentBufferUsage == 4));

        receivePort.Close();
        if (discard)
        {
            reader.DiscardBuffer();
        }
        receivePort.Open();

        sendPort.Write("B\n");
        Assert.True(WaitForStats(reader, static x => x.TotalLinesReceived >= 2));

        sendPort.Close();

        Assert.Equal(["A", expected], list);
    }

    [Fact]
    public void TestErrorHandlerException()
    {
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        var list = new List<string>();
        var errorCount = 0;
        using var lineEvent = new ManualResetEventSlim(false);

        reader.LineReceived += (_, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);

            if (line == "ERROR")
            {
                throw new InvalidOperationException("Line handler error");
            }

            if (line == "NEXT")
            {
                lineEvent.Set();
            }
        };
        reader.Error += (_, _) =>
        {
            errorCount++;
            throw new FormatException("Error handler error");
        };

        receivePort.Open();
        sendPort.Open();

        sendPort.Write("ERROR\nNEXT\n");
        Assert.True(lineEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken));

        sendPort.Close();

        Assert.Equal(2, list.Count);
        Assert.Equal("ERROR", list[0]);
        Assert.Equal("NEXT", list[1]);
        Assert.Equal(1, errorCount);

        var stats = reader.GetStatistics();
        Assert.Equal(2, stats.TotalLinesReceived);
        Assert.Equal(2, stats.TotalCallbackErrors);
        Assert.Equal(0, stats.TotalReceiveErrors);
    }

    [Fact]
    public void TestDisposeInErrorHandler()
    {
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 50);

        var list = new List<string>();
        using var disposedEvent = new ManualResetEventSlim(false);

        reader.LineReceived += (_, lineBytes) =>
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            list.Add(line);

            if (line == "ERROR")
            {
                throw new InvalidOperationException("Line handler error");
            }
        };
        reader.Error += (sender, _) =>
        {
            ((SerialLineReader)sender).Dispose();
            disposedEvent.Set();
        };

        receivePort.ReceivedBytesThreshold = 10;
        receivePort.Open();
        sendPort.Open();

        sendPort.Write("A\nERROR\nB\n");
        Assert.True(disposedEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken));
        Thread.Sleep(SendWait);

        sendPort.Close();

        Assert.Equal(2, list.Count);
        Assert.Equal("A", list[0]);
        Assert.Equal("ERROR", list[1]);

        var stats = reader.GetStatistics();
        Assert.Equal(2, stats.TotalLinesReceived);
        Assert.Equal(1, stats.TotalCallbackErrors);
        Assert.Equal(0, stats.TotalReceiveErrors);
        Assert.Equal(0, stats.CurrentBufferUsage);
    }

    [Fact]
    public void TestDisposeInErrorHandlerOnReceiveError()
    {
        using var receivePort = new SerialPort(ReceivePort, 9600);
        using var sendPort = new SerialPort(SendPort, 9600);
        using var reader = new SerialLineReader(
            receivePort,
            delimiter: [(byte)'\n'],
            maxBufferSize: 10,
            ownsSerialPort: true);

        var errors = new List<Exception>();
        using var disposedEvent = new ManualResetEventSlim(false);

        reader.BufferOverflow += (_, _) =>
        {
            receivePort.Close();
        };
        reader.Error += (sender, exception) =>
        {
            errors.Add(exception);
            ((SerialLineReader)sender).Dispose();
            disposedEvent.Set();
        };

        receivePort.ReceivedBytesThreshold = 16;
        receivePort.Open();
        sendPort.Open();

        sendPort.Write("0123456789ABCDE\n");
        Assert.True(disposedEvent.Wait(TimeSpan.FromMilliseconds(WaitTimeout), TestContext.Current.CancellationToken));
        Thread.Sleep(SendWait);

        sendPort.Close();

        Assert.Single(errors);
        Assert.IsType<InvalidOperationException>(errors[0]);
        Assert.False(receivePort.IsOpen);

        var stats = reader.GetStatistics();
        Assert.Equal(1, stats.TotalReceiveErrors);
        Assert.Equal(0, stats.TotalCallbackErrors);
        Assert.Equal(0, stats.CurrentBufferUsage);
    }
}
