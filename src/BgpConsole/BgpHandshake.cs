namespace BgpConsole;

/// <summary>
/// Establishes one BGP-4 session over an already connected, unbuffered duplex stream.
/// </summary>
public static class BgpHandshake
{
    /// <summary>
    /// Wire type of an OPEN message.
    /// </summary>
    private const byte Open = 1;

    /// <summary>
    /// Wire type of a NOTIFICATION message.
    /// </summary>
    private const byte Notification = 3;

    /// <summary>
    /// OPEN Message Error / Bad Peer AS. This notification carries no diagnostic data.
    /// </summary>
    private static readonly BgpNotificationMessage BadPeerAs = new(2, 2);

    /// <summary>
    /// Wire type of a KEEPALIVE message.
    /// </summary>
    private const byte Keepalive = 4;

    /// <summary>
    /// Exchanges OPEN and KEEPALIVE in order. Successful completion means Established.
    /// </summary>
    /// <param name="stream">Caller-owned connection. Do not use it concurrently; close it if the handshake fails.</param>
    /// <param name="localOpen">Local identity, hold time and capabilities to advertise.</param>
    /// <param name="expectedPeerAs">Expected two-octet AS in the peer's OPEN.</param>
    /// <param name="cancellationToken">Bounds the handshake and cancels pending reads or writes.</param>
    /// <returns>The peer's validated OPEN, including its identifier and advertised (not necessarily negotiated) capabilities.</returns>
    /// <exception cref="BgpNotificationException">The peer terminated the handshake with a NOTIFICATION.</exception>
    public static async Task<BgpOpenMessage> EstablishAsync(Stream stream, BgpOpenMessage localOpen,
        ushort expectedPeerAs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(localOpen);
        if (localOpen.Identifier == 0 || localOpen.HoldTime is 1 or 2)
        {
            throw new ArgumentException("Local OPEN requires a nonzero identifier and a hold time of zero or at least three seconds.", nameof(localOpen));
        }

        byte[] buffer = new byte[BgpMessageHeader.MaxLength];
        int length = localOpen.Write(buffer.AsSpan(BgpMessageHeader.Size));
        await BgpMessageWriter.WriteAsync(stream, Open, buffer, length, cancellationToken);

        var header = await BgpMessageReader.ReadAsync(stream, buffer, cancellationToken)
            ?? throw new EndOfStreamException("Peer disconnected while waiting for OPEN.");
        ThrowIfNotification(header, buffer);
        if (header.Type != Open)
        {
            throw new InvalidDataException($"Expected OPEN, received message type {header.Type}.");
        }

        var peer = BgpOpenMessage.Read(buffer.AsSpan(BgpMessageHeader.Size, header.Length - BgpMessageHeader.Size));
        if (peer.MyAs != expectedPeerAs)
        {
            length = BadPeerAs.Write(buffer.AsSpan(BgpMessageHeader.Size));
            await BgpMessageWriter.WriteAsync(stream, Notification, buffer, length, cancellationToken);
            throw new InvalidDataException($"Expected peer AS {expectedPeerAs}, received {peer.MyAs}.");
        }

        if (peer.Identifier == 0 || (peer.MyAs == localOpen.MyAs && peer.Identifier == localOpen.Identifier))
        {
            throw new InvalidDataException("Peer OPEN has a zero identifier or duplicates our identifier within the same AS.");
        }

        if (peer.HoldTime is 1 or 2)
        {
            throw new InvalidDataException($"Unacceptable peer hold time: {peer.HoldTime} seconds.");
        }

        await BgpMessageWriter.WriteAsync(stream, Keepalive, buffer, 0, cancellationToken);
        header = await BgpMessageReader.ReadAsync(stream, buffer, cancellationToken)
            ?? throw new EndOfStreamException("Peer disconnected while waiting for KEEPALIVE.");
        ThrowIfNotification(header, buffer);
        if (header.Type != Keepalive || header.Length != BgpMessageHeader.Size)
        {
            throw new InvalidDataException($"Expected an empty KEEPALIVE, received message type {header.Type} with length {header.Length}.");
        }

        return peer;
    }

    /// <summary>
    /// Surfaces the peer's rejection without replying to a NOTIFICATION.
    /// </summary>
    /// <param name="header">Header of the frame just received.</param>
    /// <param name="buffer">Receive buffer containing the complete frame.</param>
    private static void ThrowIfNotification(BgpMessageHeader header, ReadOnlySpan<byte> buffer)
    {
        if (header.Type == Notification)
        {
            throw new BgpNotificationException(BgpNotificationMessage.Read(buffer[BgpMessageHeader.Size..header.Length]));
        }
    }
}

/// <summary>
/// Reports a NOTIFICATION received from the remote peer.
/// </summary>
/// <param name="notification">The peer's decoded error code, subcode and diagnostic data.</param>
public sealed class BgpNotificationException(BgpNotificationMessage notification)
    : IOException(notification is { ErrorCode: 2, ErrorSubcode: 2 }
        ? "Peer reported OPEN Message Error / Bad Peer AS (2/2)."
        : $"Peer reported BGP NOTIFICATION {notification.ErrorCode}/{notification.ErrorSubcode}.")
{
    /// <summary>
    /// Gets the original peer notification, including opaque diagnostic bytes.
    /// </summary>
    public BgpNotificationMessage Notification { get; } = notification;
}
