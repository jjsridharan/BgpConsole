namespace BgpConsole.Tests;

/// <summary>
/// Verifies outgoing frame boundaries when reusing a larger buffer.
/// </summary>
public sealed class BgpMessageWriterTests
{
    /// <summary>
    /// Writes OPEN followed by KEEPALIVE without resending the previous payload.
    /// </summary>
    [Fact]
    public async Task WritesOnlyPopulatedBytesForEachFrame()
    {
        using var stream = new MemoryStream();
        byte[] buffer = new byte[4096];
        var open = new BgpOpenMessage(64512, 90, 0xc0000201, []);
        int payloadLength = open.Write(buffer.AsSpan(BgpMessageHeader.Size));

        await BgpMessageWriter.WriteAsync(stream, 1, buffer, payloadLength);
        await BgpMessageWriter.WriteAsync(stream, 4, buffer, 0);

        byte[] expected = Convert.FromHexString("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF001D0104FC00005AC000020100"
            + "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF001304");
        Assert.Equal(expected, stream.ToArray());
    }

    /// <summary>
    /// Rejects an oversized frame even when its backing buffer would fit it.
    /// </summary>
    [Fact]
    public async Task OversizedFrameWritesNothing()
    {
        using var stream = new MemoryStream();
        byte[] buffer = new byte[4097];

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await BgpMessageWriter.WriteAsync(stream, 2, buffer, buffer.Length - BgpMessageHeader.Size);
        });
        Assert.Equal(0, stream.Length);
    }
}
