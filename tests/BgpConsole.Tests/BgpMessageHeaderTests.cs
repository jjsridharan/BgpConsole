namespace BgpConsole.Tests;

/// <summary>
/// Checks framing against wire bytes independent of the encoder.
/// </summary>
public sealed class BgpMessageHeaderTests
{
    /// <summary>
    /// Verifies the KEEPALIVE wire image and the standard maximum-length UPDATE header.
    /// </summary>
    /// <param name="hex">Expected header bytes in network order.</param>
    /// <param name="length">Expected total message length.</param>
    /// <param name="type">Expected message type.</param>
    [Theory]
    [InlineData("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF001304", 19, 4)]
    [InlineData("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF100002", 4096, 2)]
    public void ReadsAndWritesKnownHeader(string hex, ushort length, byte type)
    {
        byte[] wire = Convert.FromHexString(hex);
        var header = new BgpMessageHeader(length, type);
        Assert.Equal(header, BgpMessageHeader.Read(wire));

        byte[] buffer = new byte[20];
        buffer[^1] = 0xab;
        header.Write(buffer);
        Assert.Equal(wire, buffer[..19]);
        Assert.Equal(0xab, buffer[^1]);
    }

    /// <summary>
    /// Rejects truncated headers, a damaged marker, and out-of-range wire lengths.
    /// </summary>
    /// <param name="hex">Invalid wire header.</param>
    [Theory]
    [InlineData("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF0013")]
    [InlineData("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFE001304")]
    [InlineData("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF001204")]
    [InlineData("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF100102")]
    public void RejectsInvalidWireHeader(string hex)
    {
        byte[] wire = Convert.FromHexString(hex);
        Assert.Throws<InvalidDataException>(() =>
        {
            BgpMessageHeader.Read(wire);
        });
    }
}
