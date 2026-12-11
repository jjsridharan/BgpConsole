namespace BgpConsole;

/// <summary>
/// BGP OPEN optional parameter types understood by the codec.
/// </summary>
internal enum BgpOpenParameterType : byte
{
    Capabilities = 2,
}

/// <summary>
/// Capability codes interpreted by session negotiation.
/// </summary>
internal enum BgpCapabilityCode : byte
{
    Multiprotocol = 1,
    ExtendedNextHop = 5,
    AddPath = 69,
}

/// <summary>
/// Two-octet BGP address family identifiers, distinct from socket address families.
/// </summary>
internal enum BgpAfi : ushort
{
    Ipv4 = 1,
    Ipv6 = 2,
}

/// <summary>
/// Subsequent address family identifiers used with a BGP AFI.
/// </summary>
internal enum BgpSafi : byte
{
    Unicast = 1,
}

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
