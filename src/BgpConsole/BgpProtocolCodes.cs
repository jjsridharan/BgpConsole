namespace BgpConsole;

/// <summary>
/// BGP message types handled by the session.
/// </summary>
internal enum BgpMessageType : byte
{
    Open = 1,
    Update = 2,
    Notification = 3,
    Keepalive = 4,
}

/// <summary>
/// NOTIFICATION error categories currently sent by the session.
/// </summary>
internal enum BgpErrorCode : byte
{
    OpenMessageError = 2,
    HoldTimerExpired = 4,
    Cease = 6,
}

/// <summary>
/// Reasons used with the OPEN Message Error category.
/// </summary>
internal enum BgpOpenErrorSubcode : byte
{
    BadPeerAs = 2,
}

/// <summary>
/// Reasons used with the Cease category.
/// </summary>
internal enum BgpCeaseSubcode : byte
{
    ConnectionCollisionResolution = 7,
}
