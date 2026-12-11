namespace BgpConsole;

/// <summary>
/// A BGP NOTIFICATION payload. Unknown codes and diagnostic data are preserved.
/// </summary>
/// <param name="ErrorCode">Error category reported by the sender.</param>
/// <param name="ErrorSubcode">Reason within that category, or zero when unspecified.</param>
/// <param name="Data">Optional diagnostic bytes whose meaning depends on the error.</param>
public sealed record BgpNotificationMessage(byte ErrorCode, byte ErrorSubcode, ReadOnlyMemory<byte> Data = default)
{
    /// <summary>
    /// The peer's OPEN did not advertise the configured AS.
    /// </summary>
    internal static BgpNotificationMessage BadPeerAs { get; } =
        new((byte)BgpErrorCode.OpenMessageError, (byte)BgpOpenErrorSubcode.BadPeerAs);

    /// <summary>
    /// No qualifying message arrived before the hold deadline. This category has no subcode.
    /// </summary>
    internal static BgpNotificationMessage HoldTimerExpired { get; } =
        new((byte)BgpErrorCode.HoldTimerExpired, 0);

    /// <summary>
    /// The connection lost collision resolution to another candidate.
    /// </summary>
    internal static BgpNotificationMessage ConnectionCollisionResolution { get; } =
        new((byte)BgpErrorCode.Cease, (byte)BgpCeaseSubcode.ConnectionCollisionResolution);

    /// <summary>
    /// Reads a complete payload and retains its diagnostic data independently of the receive buffer.
    /// </summary>
    /// <param name="source">Payload bytes following the common BGP header.</param>
    /// <returns>The decoded notification.</returns>
    public static BgpNotificationMessage Read(ReadOnlySpan<byte> source)
    {
        if (source.Length < 2)
        {
            throw new InvalidDataException("A NOTIFICATION requires an error code and subcode.");
        }

        return new BgpNotificationMessage(source[0], source[1], source[2..].ToArray());
    }

    /// <summary>
    /// Writes the error code, subcode and diagnostic data without the common BGP header.
    /// </summary>
    /// <param name="destination">Buffer for the notification payload.</param>
    /// <returns>The number of payload bytes written.</returns>
    public int Write(Span<byte> destination)
    {
        if (destination.Length < 2 || Data.Length > destination.Length - 2)
        {
            throw new ArgumentException("Buffer is too small for the NOTIFICATION payload.", nameof(destination));
        }

        destination[0] = ErrorCode;
        destination[1] = ErrorSubcode;
        Data.Span.CopyTo(destination[2..]);
        return 2 + Data.Length;
    }
}
