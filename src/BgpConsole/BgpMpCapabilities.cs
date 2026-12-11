using System.Buffers.Binary;

namespace BgpConsole;

/// <summary>
/// MP families require mutual advertisement. RFC 8950 capability 5 instead describes what its sender can receive.
/// </summary>
/// <param name="Ipv4">Both sides offered MP IPv4 unicast.</param>
/// <param name="Ipv6">Both sides offered MP IPv6 unicast.</param>
/// <param name="SendExtended">The remote speaker accepts IPv6 next hops for IPv4 unicast.</param>
/// <param name="ReceiveExtended">The local speaker advertised that it accepts this encoding.</param>
internal readonly record struct BgpMpCapabilities(bool Ipv4, bool Ipv6, bool SendExtended, bool ReceiveExtended)
{
    /// <summary>
    /// Computes new permissions from this connection's OPENs.
    /// </summary>
    /// <param name="local">Local OPEN.</param>
    /// <param name="remote">Received OPEN.</param>
    /// <returns>Per-session permissions.</returns>
    internal static BgpMpCapabilities Negotiate(BgpOpenMessage local, BgpOpenMessage remote)
    {
        return new(OffersFamily(local, BgpAfi.Ipv4) && OffersFamily(remote, BgpAfi.Ipv4), BgpIpv6Unicast.Negotiated(local, remote),
            OffersExtended(remote), OffersExtended(local));
    }

    /// <summary>
    /// Checks the MP unicast family and direction-specific next-hop encoding before delivery.
    /// </summary>
    /// <param name="update">UPDATE with classic or multiprotocol routes.</param>
    /// <param name="sending">True for outgoing UPDATEs.</param>
    /// <returns>False if an MP family or IPv6 next-hop encoding was not advertised.</returns>
    internal bool Allows(BgpUpdateMessage update, bool sending)
    {
        foreach (var attr in update.Attributes)
        {
            if (attr.IsIpv6Unicast && !Ipv6)
            {
                return false;
            }
            if (attr.IsIpv4Unicast && (!Ipv4 || (attr.Type == BgpPathAttributeType.MpReach && attr.Value.Length >= 4 &&
                attr.Value.Span[3] is 16 or 32 && !(sending ? SendExtended : ReceiveExtended))))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Checks the unicast AFI/SAFI in a multiprotocol capability, ignoring the reserved octet.
    /// </summary>
    /// <param name="open">OPEN to inspect.</param>
    /// <param name="afi">IPv4 or IPv6 AFI.</param>
    /// <returns>Whether that family was offered.</returns>
    internal static bool OffersFamily(BgpOpenMessage open, BgpAfi afi)
    {
        foreach (var cap in open.Capabilities)
        {
            var value = cap.Value.Span;
            if ((BgpCapabilityCode)cap.Code == BgpCapabilityCode.Multiprotocol && value.Length == 4 &&
                BinaryPrimitives.ReadUInt16BigEndian(value) == (ushort)afi && (BgpSafi)value[3] == BgpSafi.Unicast)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Finds the IPv4/unicast/IPv6 tuple among the receiver's extended next-hop encodings.
    /// </summary>
    /// <param name="open">Receiver's OPEN.</param>
    /// <returns>Whether the exact tuple was advertised.</returns>
    private static bool OffersExtended(BgpOpenMessage open)
    {
        bool found = false;
        foreach (var cap in open.Capabilities)
        {
            if ((BgpCapabilityCode)cap.Code != BgpCapabilityCode.ExtendedNextHop)
            {
                continue;
            }
            var value = cap.Value.Span;
            if (value.IsEmpty || value.Length % 6 != 0)
            {
                throw new InvalidDataException("Extended Next Hop capability requires complete six-byte tuples.");
            }
            while (!value.IsEmpty)
            {
                // RFC 8950 uses two octets for each tuple field, including SAFI.
                found |= BinaryPrimitives.ReadUInt16BigEndian(value) == (ushort)BgpAfi.Ipv4 &&
                    BinaryPrimitives.ReadUInt16BigEndian(value[2..]) == (ushort)BgpSafi.Unicast &&
                    BinaryPrimitives.ReadUInt16BigEndian(value[4..]) == (ushort)BgpAfi.Ipv6;
                value = value[6..];
            }
        }
        return found;
    }
}
