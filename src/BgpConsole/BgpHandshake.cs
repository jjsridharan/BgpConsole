namespace BgpConsole;

/// <summary>
/// Establishes one BGP-4 session over an already connected, unbuffered duplex stream.
/// </summary>
public static class BgpHandshake
{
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
        var peer = await ExchangeOpenAsync(stream, localOpen, expectedPeerAs, cancellationToken);
        await ConfirmAsync(stream, cancellationToken);
        return peer;
    }

    /// <summary>
    /// Exchanges OPENs up to the point where the connection owner can resolve a collision.
    /// </summary>
    /// <param name="stream">Candidate connection.</param>
    /// <param name="localOpen">Local OPEN to send.</param>
    /// <param name="expectedPeerAs">Configured peer AS.</param>
    /// <param name="cancellationToken">Cancels the exchange.</param>
    /// <param name="openSent">Optional progress callback after the complete local OPEN has been written.</param>
    /// <returns>The validated remote OPEN.</returns>
    internal static async Task<BgpOpenMessage> ExchangeOpenAsync(Stream stream, BgpOpenMessage localOpen,
        ushort expectedPeerAs, CancellationToken cancellationToken, Action? openSent = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(localOpen);
        if (localOpen.Identifier == 0 || localOpen.HoldTime is 1 or 2)
        {
            throw new ArgumentException("Local OPEN requires a nonzero identifier and a hold time of zero or at least three seconds.", nameof(localOpen));
        }

        byte[] buffer = new byte[BgpMessageHeader.MaxLength];
        int length = localOpen.Write(buffer.AsSpan(BgpMessageHeader.Size));
        await BgpMessageWriter.WriteAsync(stream, (byte)BgpMessageType.Open, buffer, length, cancellationToken);
        openSent?.Invoke();

        var header = await BgpMessageReader.ReadAsync(stream, buffer, cancellationToken)
            ?? throw new EndOfStreamException("Peer disconnected while waiting for OPEN.");
        ThrowIfNotification(header, buffer);
        if (header.Type != (byte)BgpMessageType.Open)
        {
            throw new InvalidDataException($"Expected OPEN, received message type {header.Type}.");
        }

        var peer = BgpOpenMessage.Read(buffer.AsSpan(BgpMessageHeader.Size, header.Length - BgpMessageHeader.Size));
        if (peer.MyAs != expectedPeerAs)
        {
            length = BgpNotificationMessage.BadPeerAs.Write(buffer.AsSpan(BgpMessageHeader.Size));
            await BgpMessageWriter.WriteAsync(stream, (byte)BgpMessageType.Notification, buffer, length, cancellationToken);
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

        return peer;
    }

    /// <summary>
    /// Confirms a selected connection before it may be reported as Established.
    /// </summary>
    /// <param name="stream">Selected connection.</param>
    /// <param name="cancellationToken">Cancels the exchange.</param>
    internal static async Task ConfirmAsync(Stream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[BgpMessageHeader.MaxLength];
        await BgpMessageWriter.WriteAsync(stream, (byte)BgpMessageType.Keepalive, buffer, 0, cancellationToken);
        var header = await BgpMessageReader.ReadAsync(stream, buffer, cancellationToken)
            ?? throw new EndOfStreamException("Peer disconnected while waiting for KEEPALIVE.");
        ThrowIfNotification(header, buffer);
        if (header.Type != (byte)BgpMessageType.Keepalive || header.Length != BgpMessageHeader.Size)
        {
            throw new InvalidDataException($"Expected an empty KEEPALIVE, received message type {header.Type} with length {header.Length}.");
        }

    }

    /// <summary>
    /// Surfaces the peer's rejection without replying to a NOTIFICATION.
    /// </summary>
    /// <param name="header">Header of the frame just received.</param>
    /// <param name="buffer">Receive buffer containing the complete frame.</param>
    private static void ThrowIfNotification(BgpMessageHeader header, ReadOnlySpan<byte> buffer)
    {
        if (header.Type == (byte)BgpMessageType.Notification)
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
    : IOException(notification is { ErrorCode: (byte)BgpErrorCode.OpenMessageError, ErrorSubcode: (byte)BgpOpenErrorSubcode.BadPeerAs }
        ? "Peer reported OPEN Message Error / Bad Peer AS (2/2)."
        : $"Peer reported BGP NOTIFICATION {notification.ErrorCode}/{notification.ErrorSubcode}.")
{
    /// <summary>
    /// Gets the original peer notification, including opaque diagnostic bytes.
    /// </summary>
    public BgpNotificationMessage Notification { get; } = notification;
}
