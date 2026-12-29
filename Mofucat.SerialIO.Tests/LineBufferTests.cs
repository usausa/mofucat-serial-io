namespace Mofucat.SerialIO;

using System.Globalization;
using System.Text;

public sealed class LineBufferTests
{
    // ------------------------------------------------------------
    // Helper
    // ------------------------------------------------------------

    private static LineBuffer CreateBuffer(string delimiter, int capacity) =>
        new(Encoding.ASCII.GetBytes(delimiter), capacity);

    private static List<string> Receive(LineBuffer buffer, params string[] chunks)
    {
        var results = new List<string>();
        foreach (var chunk in chunks)
        {
            var bytes = Encoding.ASCII.GetBytes(chunk).AsSpan();
            while (bytes.Length > 0)
            {
                var space = buffer.FreeSpace;
                var size = Math.Min(bytes.Length, space.Count);
                bytes[..size].CopyTo(space);
                buffer.Advance(size);
                bytes = bytes[size..];

                LineReadResult result;
                while ((result = buffer.Read(out var data)) != LineReadResult.None)
                {
                    results.Add(result == LineReadResult.Line ? Encoding.ASCII.GetString(data) : $"overflow:{data.Length}");
                }
            }
        }

        return results;
    }

    // ------------------------------------------------------------
    // Line
    // ------------------------------------------------------------

    [Fact]
    public void TestSplitLine()
    {
        using var buffer = CreateBuffer("\n", 50);

        Assert.Empty(Receive(buffer, "Partial"));
        Assert.Equal(7, buffer.Count);
        Assert.Empty(Receive(buffer, "Data"));
        Assert.Equal(11, buffer.Count);
        Assert.Equal(["PartialDataHere"], Receive(buffer, "Here\n"));
        Assert.Equal(0, buffer.Count);
    }

    [Fact]
    public void TestMultipleLines()
    {
        using var buffer = CreateBuffer("\n", 50);

        Assert.Equal(["A", "BC", "DEF"], Receive(buffer, "A\nBC\nDEF\nrest"));
        Assert.Equal(4, buffer.Count);
        Assert.Equal(["rest"], Receive(buffer, "\n"));
    }

    [Fact]
    public void TestEmptyLines()
    {
        using var buffer = CreateBuffer("\n", 50);

        Assert.Equal("||A|", String.Join('|', Receive(buffer, "\n\nA\n\n")));
    }

    [Theory]
    [InlineData("\n", "123456789")]
    [InlineData("\r\n", "12345678")]
    [InlineData("\r\n\r\n", "123456")]
    public void TestLongestLine(string delimiter, string line)
    {
        using var buffer = CreateBuffer(delimiter, 10);

        Assert.Equal([line, line], Receive(buffer, line + delimiter + line + delimiter));
    }

    [Theory]
    [InlineData("\r", "\n\r\n")]
    [InlineData("\r\n", "\r\n")]
    [InlineData("\r\n\r", "\n")]
    public void TestSplitDelimiter(string first, string second)
    {
        using var buffer = CreateBuffer("\r\n\r\n", 10);

        Assert.Equal(["ABC"], Receive(buffer, "ABC\r\n\r\n"));
        Assert.Empty(Receive(buffer, "XY" + first));
        Assert.Equal(["XY"], Receive(buffer, second));
    }

    // ------------------------------------------------------------
    // Overflow
    // ------------------------------------------------------------

    [Fact]
    public void TestOverflowDiscardsUntilDelimiter()
    {
        using var buffer = CreateBuffer("\n", 10);

        Assert.Equal(["overflow:10"], Receive(buffer, "ABCDEFGHIJ"));
        Assert.Equal(0, buffer.Count);
        Assert.Empty(Receive(buffer, "KLM"));
        Assert.Equal(["overflow:5", "OK"], Receive(buffer, "NO\nOK\n"));
    }

    [Fact]
    public void TestOverflowEndsAtDelimiter()
    {
        using var buffer = CreateBuffer("\n", 10);

        Assert.Equal(["overflow:10", "OK"], Receive(buffer, "ABCDEFGHIJ\nOK\n"));
    }

    [Fact]
    public void TestOverflowRepeats()
    {
        using var buffer = CreateBuffer("\n", 10);

        Assert.Equal(["overflow:10", "overflow:10", "overflow:5", "OK"], Receive(buffer, new string('A', 25), "\nOK\n"));
    }

    [Fact]
    public void TestOverflowKeepsPartialDelimiter()
    {
        using var buffer = CreateBuffer("\r\n", 10);

        Assert.Equal(["overflow:9"], Receive(buffer, "123456789\r"));
        Assert.Equal(1, buffer.Count);
        Assert.Equal(["OK"], Receive(buffer, "\nOK\r\n"));
    }

    [Fact]
    public void TestClearAfterOverflow()
    {
        using var buffer = CreateBuffer("\n", 10);

        Assert.Equal(["overflow:10"], Receive(buffer, "ABCDEFGHIJKL"));
        Assert.Equal(2, buffer.Count);

        buffer.Clear();

        Assert.Equal(0, buffer.Count);
        Assert.Equal(["OK"], Receive(buffer, "OK\n"));
    }

    // ------------------------------------------------------------
    // Combination
    // ------------------------------------------------------------

    [Theory]
    [InlineData("\n", "\nx", 10)]
    [InlineData("\r\n", "\r\nx", 7)]
    [InlineData("aa", "ax", 10)]
    [InlineData("aab", "abx", 7)]
    [InlineData("\r\n\r\n", "\r\n", 12)]
    public void TestAllCombinations(string delimiter, string alphabet, int length)
    {
        var total = (int)Math.Pow(alphabet.Length, length);
        for (var value = 0; value < total; value++)
        {
            var data = String.Create(length, (alphabet, value), static (span, state) =>
            {
                var rest = state.value;
                foreach (ref var c in span)
                {
                    c = state.alphabet[rest % state.alphabet.Length];
                    rest /= state.alphabet.Length;
                }
            });

            for (var capacity = delimiter.Length; capacity <= delimiter.Length + 3; capacity++)
            {
                var segments = data.Split(delimiter);
                var expected = segments[..^1].Where(x => x.Length + delimiter.Length <= capacity).ToList();
                var expectedLost = data.Length - ((segments.Length - 1) * delimiter.Length) - expected.Sum(static x => x.Length);

                for (var chunkSize = 1; chunkSize <= 3; chunkSize++)
                {
                    using var buffer = CreateBuffer(delimiter, capacity);

                    var results = Receive(buffer, [.. data.Chunk(chunkSize).Select(static x => new string(x))]);

                    var lines = results.Where(static x => !x.StartsWith("overflow:", StringComparison.Ordinal));
                    var lost = results
                        .Where(static x => x.StartsWith("overflow:", StringComparison.Ordinal))
                        .Sum(static x => Int32.Parse(x.AsSpan("overflow:".Length), CultureInfo.InvariantCulture));
                    Assert.Equal(expected, lines);
                    Assert.Equal(expectedLost, lost + buffer.Count);
                }
            }
        }
    }
}
