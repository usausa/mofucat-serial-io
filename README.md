# Mofucat.SerialIO

[![NuGet](https://img.shields.io/nuget/v/Mofucat.SerialIO.svg)](https://www.nuget.org/packages/Mofucat.SerialIO)

## SerialLineReader

```csharp
using System.IO.Ports;

using Mofucat.SerialIO;

using var serialPort = new SerialPort("COM9");
using var reader = new SerialLineReader(serialPort, delimiter: [(byte)'\r']);

reader.BufferOverflow += (_, size) =>
{
    Console.WriteLine($"Warning overflow. size=[{size}])");
};
reader.LineReceived += (_, bytes) =>
{
    Console.WriteLine($"Received. bytes=[{Convert.ToHexString(bytes)}]");
};

serialPort.Open();

Console.ReadLine();

serialPort.Close();
```

### Overflow

```csharp
// Lines up to maxBufferSize bytes, including the delimiter, are received
using var reader = new SerialLineReader(serialPort, maxBufferSize: 256);

// A longer line is discarded up to the next delimiter
// Raised each time bytes are discarded
reader.BufferOverflow += (_, size) =>
{
    Console.WriteLine($"Overflow. size=[{size}]");
};
```

### Error and reopen

```csharp
// Exceptions thrown while receiving or by the event handlers
// Disconnection while idle is not reported
reader.Error += (_, exception) =>
{
    Console.WriteLine($"Error. message=[{exception.Message}]");
};

// The port is not reopened automatically
// Discard the incomplete line before reopening the same port
serialPort.Close();
reader.DiscardBuffer();
serialPort.Open();
```

### Event handlers

```csharp
// Handlers are called one at a time on a thread pool thread
// Do not wait in a handler for another thread that uses the reader (use BeginInvoke, not Invoke)
reader.LineReceived += (_, bytes) =>
{
    var line = Encoding.UTF8.GetString(bytes);
    Dispatcher.BeginInvoke(() => TextBox.Text = line);
};
```
