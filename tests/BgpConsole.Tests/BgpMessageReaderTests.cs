namespace BgpConsole.Tests;

/// <summary>
/// Verifies framing when stream reads do not coincide with BGP message boundaries.
/// </summary>
public sealed class BgpMessageReaderTests
{
    /// <summary>
    /// Wire bytes of an OPEN followed immediately by a KEEPALIVE.
    /// </summary>
    private const string Frames = "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF001D0104FC00005AC000020100"
        + "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF001304";

    /// <summary>
    /// Reads the two messages independently and distinguishes a zero-length payload from EOF.
    /// </summary>
    /// <param name="chunkSize">Maximum bytes the stream returns per read.</param>
    [Theory]
    [InlineData(3)]
    [InlineData(64)]
    public async Task ReadsOpenThenKeepaliveThenCleanEof(int chunkSize)
    {
        using var stream = new ChunkedStream(Convert.FromHexString(Frames), chunkSize);
        byte[] buffer = new byte[4096];

        Assert.Equal(new BgpMessageHeader(29, 1), await BgpMessageReader.ReadAsync(stream, buffer));
        Assert.Equal(Convert.FromHexString("04FC00005AC000020100"), buffer[19..29]);
        Assert.Equal(new BgpMessageHeader(19, 4), await BgpMessageReader.ReadAsync(stream, buffer));
        Assert.Null(await BgpMessageReader.ReadAsync(stream, buffer));
    }

    /// <summary>
    /// Reports EOF inside either a header or a payload as a truncated frame.
    /// </summary>
    /// <param name="available">Bytes of the first frame delivered before disconnect.</param>
    [Theory]
    [InlineData(18)]
    [InlineData(28)]
    public async Task RejectsTruncatedFrame(int available)
    {
        using var stream = new MemoryStream(Convert.FromHexString(Frames)[..available]);
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
        {
            await BgpMessageReader.ReadAsync(stream, new byte[4096]);
        });
    }

    /// <summary>
    /// Limits reads to reproducible fragments without sockets or delays.
    /// </summary>
    /// <param name="bytes">Stream contents.</param>
    /// <param name="chunkSize">Maximum number of bytes returned at once.</param>
    private sealed class ChunkedStream(byte[] bytes, int chunkSize) : MemoryStream(bytes)
    {
        /// <inheritdoc/>
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return base.ReadAsync(buffer[..Math.Min(chunkSize, buffer.Length)], cancellationToken);
        }
    }
}
