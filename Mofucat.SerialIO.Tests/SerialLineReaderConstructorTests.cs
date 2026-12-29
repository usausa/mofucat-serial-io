namespace Mofucat.SerialIO;

using System.IO.Ports;

public sealed class SerialLineReaderConstructorTests
{
    [Fact]
    public void TestConstructorValidation()
    {
        using var port = new SerialPort();

        Assert.Throws<ArgumentNullException>(() => new SerialLineReader(null!));
        Assert.Throws<ArgumentException>(() => new SerialLineReader(port, delimiter: []));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SerialLineReader(port, delimiter: [(byte)'\n'], maxBufferSize: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SerialLineReader(port, delimiter: "\r\n"u8.ToArray(), maxBufferSize: 1));
    }
}
