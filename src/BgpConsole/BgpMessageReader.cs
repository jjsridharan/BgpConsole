namespace BgpConsole;

/// <summary>
/// Reads one BGP frame at a time without taking ownership of the stream or buffer.
/// </summary>
public static class BgpMessageReader
{
    /// <summary>
    /// Reads a header and its payload without consuming bytes from the next message.
    /// </summary>
    /// <param name="stream">Connected stream. Only one reader may consume it at a time.</param>
    /// <param name="buffer">Reusable storage for the entire frame; 4096 bytes fits every standard message.</param>
    /// <param name="cancellationToken">Cancels the read. After cancellation or failure, do not assume the stream is at a frame boundary.</param>
    /// <returns>The header, or null for EOF between messages. The payload occupies buffer[19..header.Length].</returns>
    /// <exception cref="EndOfStreamException">The peer disconnected partway through a frame.</exception>
    public static async ValueTask<BgpMessageHeader?> ReadAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (buffer.Length < BgpMessageHeader.Size)
        {
            throw new ArgumentException("Buffer is too small for a BGP header.", nameof(buffer));
        }

        var headerBytes = buffer[..BgpMessageHeader.Size];
        int count = await stream.ReadAtLeastAsync(headerBytes, headerBytes.Length, throwOnEndOfStream: false, cancellationToken);
        if (count == 0)
        {
            return null;
        }

        if (count != headerBytes.Length)
        {
            throw new EndOfStreamException("Peer disconnected during the BGP header.");
        }

        var header = BgpMessageHeader.Read(headerBytes.Span);
        if (header.Length > buffer.Length)
        {
            throw new ArgumentException($"Buffer is too small for the {header.Length}-byte BGP frame.", nameof(buffer));
        }

        await stream.ReadExactlyAsync(buffer[BgpMessageHeader.Size..header.Length], cancellationToken);
        return header;
    }
}
