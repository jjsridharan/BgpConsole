namespace BgpConsole;

/// <summary>
/// Frames an already encoded payload in place and writes it to a stream.
/// </summary>
public static class BgpMessageWriter
{
    /// <summary>
    /// Writes one BGP frame without copying the payload or flushing the stream.
    /// </summary>
    /// <param name="stream">Destination stream. The caller must serialize writes.</param>
    /// <param name="type">Wire message type for the prepared payload.</param>
    /// <param name="buffer">Caller-owned buffer with space for the header before the payload. Do not reuse it until the write completes.</param>
    /// <param name="payloadLength">Number of prepared bytes starting at <see cref="BgpMessageHeader.Size"/>; zero for KEEPALIVE.</param>
    /// <param name="cancellationToken">Cancels the write. A failed or canceled write may have sent a partial frame.</param>
    /// <returns>The completion of the local stream write, not an acknowledgment from the peer.</returns>
    public static ValueTask WriteAsync(Stream stream, byte type, Memory<byte> buffer, int payloadLength, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegative(payloadLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payloadLength, BgpMessageHeader.MaxLength - BgpMessageHeader.Size);
        int length = BgpMessageHeader.Size + payloadLength;
        if (buffer.Length < length)
        {
            throw new ArgumentException($"Buffer is too small for the {length}-byte BGP frame.", nameof(buffer));
        }

        var header = new BgpMessageHeader((ushort)length, type);
        header.Write(buffer.Span);
        return stream.WriteAsync(buffer[..length], cancellationToken);
    }
}
