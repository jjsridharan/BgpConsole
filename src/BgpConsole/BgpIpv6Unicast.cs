using System.Net;
using System.Net.Sockets;

namespace BgpConsole;

/// <summary>
/// MP-BGP IPv6 unicast (AFI 2, SAFI 1), without ADD-PATH.
/// </summary>
public static class BgpIpv6Unicast
{
    /// <summary>
    /// True if both OPENs advertise this address family, independent of the TCP address family.
    /// </summary>
    /// <param name="local">The local OPEN for this connection.</param>
    /// <param name="peer">The peer OPEN for this connection.</param>
    /// <returns>Whether IPv6 unicast is usable on this session.</returns>
    public static bool Negotiated(BgpOpenMessage local, BgpOpenMessage peer)
    {
        return BgpMpCapabilities.OffersFamily(local, 2) && BgpMpCapabilities.OffersFamily(peer, 2);
    }

    /// <summary>
    /// Encodes MP_REACH with a single IPv6 next hop, or MP_UNREACH if the next hop is null.
    /// An empty withdrawal list encodes IPv6 End-of-RIB.
    /// </summary>
    /// <param name="prefixes">IPv6 networks sharing one attribute.</param>
    /// <param name="nextHop">IPv6 next hop for announcements; null for withdrawals.</param>
    /// <returns>An optional, non-transitive path attribute.</returns>
    public static BgpPathAttribute Encode(IReadOnlyList<IPNetwork> prefixes, IPAddress? nextHop = null)
    {
        return EncodeFamily(2, prefixes, nextHop);
    }

    /// <summary>
    /// Encodes IPv4 NLRI with an IPv6 next hop, or IPv4 MP_UNREACH when no next hop is supplied.
    /// </summary>
    /// <param name="prefixes">IPv4 networks in wire order.</param>
    /// <param name="nextHop">IPv6 next hop, or null for withdrawal.</param>
    /// <returns>The IPv4-unicast MP attribute.</returns>
    public static BgpPathAttribute EncodeIpv4(IReadOnlyList<IPNetwork> prefixes, IPAddress? nextHop = null)
    {
        return EncodeFamily(1, prefixes, nextHop);
    }

    /// <summary>
    /// Writes MP NLRI at the prefix family's width, independent of next-hop width.
    /// </summary>
    /// <param name="afi">NLRI address family (1 or 2).</param>
    /// <param name="prefixes">Networks of that family.</param>
    /// <param name="nextHop">IPv6 next hop or null.</param>
    /// <returns>Encoded attribute.</returns>
    private static BgpPathAttribute EncodeFamily(byte afi, IReadOnlyList<IPNetwork> prefixes, IPAddress? nextHop)
    {
        if (nextHop is not null && nextHop.AddressFamily != AddressFamily.InterNetworkV6)
        {
            throw new ArgumentException("Expected an IPv6 next hop.", nameof(nextHop));
        }

        int size = nextHop is null ? 3 : 21;
        foreach (var prefix in prefixes)
        {
            if (prefix.BaseAddress.AddressFamily != (afi == 1 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6))
            {
                throw new ArgumentException($"Prefix does not match MP NLRI AFI {afi}.", nameof(prefixes));
            }
            size = checked(size + 1 + (prefix.PrefixLength + 7) / 8);
        }

        byte[] value = new byte[size];
        value[1] = afi;
        value[2] = 1;
        int offset = 3;
        if (nextHop is not null)
        {
            value[3] = 16;
            nextHop.TryWriteBytes(value.AsSpan(4, 16), out _);
            offset = 21;
        }

        Span<byte> address = stackalloc byte[16];
        foreach (var prefix in prefixes)
        {
            value[offset++] = (byte)prefix.PrefixLength;
            prefix.BaseAddress.TryWriteBytes(address, out _);
            int count = (prefix.PrefixLength + 7) / 8;
            address[..count].CopyTo(value.AsSpan(offset));
            offset += count;
        }

        return new(BgpPathAttributeFlags.Optional,
            nextHop is null ? BgpPathAttributeType.MpUnreach : BgpPathAttributeType.MpReach, value);
    }

    /// <summary>
    /// Reads an IPv6 reachability attribute, preserving the optional second (link-local) next hop.
    /// </summary>
    /// <param name="attribute">An MP_REACH or MP_UNREACH attribute.</param>
    /// <returns>Advertised next hops and prefixes. Withdrawals have no next hops.</returns>
    public static (IPAddress[] NextHops, List<IPNetwork> Prefixes) Decode(BgpPathAttribute attribute)
    {
        return DecodeFamily(attribute, 2);
    }

    /// <summary>
    /// Reads MP IPv4 NLRI, including announcements with IPv6 next hops and withdrawals without any next hop.
    /// </summary>
    /// <param name="attribute">An IPv4-unicast MP attribute.</param>
    /// <returns>Next hops and IPv4 prefixes.</returns>
    public static (IPAddress[] NextHops, List<IPNetwork> Prefixes) DecodeIpv4(BgpPathAttribute attribute)
    {
        return DecodeFamily(attribute, 1);
    }

    /// <summary>
    /// Decodes one specified unicast NLRI family with the advertised next-hop width.
    /// </summary>
    /// <param name="attribute">Bounded attribute envelope.</param>
    /// <param name="afi">Expected NLRI address family.</param>
    /// <returns>Next hops and networks in wire order.</returns>
    private static (IPAddress[] NextHops, List<IPNetwork> Prefixes) DecodeFamily(BgpPathAttribute attribute, byte afi)
    {
        var data = attribute.Value.Span;
        if (attribute.Type is not (BgpPathAttributeType.MpReach or BgpPathAttributeType.MpUnreach) ||
            (attribute.Flags & (BgpPathAttributeFlags.Optional | BgpPathAttributeFlags.Transitive | BgpPathAttributeFlags.Partial)) != BgpPathAttributeFlags.Optional ||
            data.Length < 3 || data[0] != 0 || data[1] != afi || data[2] != 1)
        {
            throw new InvalidDataException($"Expected MP_REACH or MP_UNREACH for AFI {afi}, SAFI 1.");
        }

        data = data[3..];
        IPAddress[] hops = [];
        if (attribute.Type == BgpPathAttributeType.MpReach)
        {
            if (data.Length < 1 || (data[0] is not (16 or 32) && !(afi == 1 && data[0] == 4)) || data.Length < 2 + data[0])
            {
                throw new InvalidDataException("Invalid MP_REACH next-hop length.");
            }

            hops = data[0] == 32 ? [new(data.Slice(1, 16)), new(data.Slice(17, 16))] : [new(data.Slice(1, data[0]))];
            data = data[(2 + data[0])..];
        }

        List<IPNetwork> prefixes = [];
        Span<byte> address = stackalloc byte[16];
        while (!data.IsEmpty)
        {
            int bits = data[0];
            int count = (bits + 7) / 8;
            if (bits > (afi == 1 ? 32 : 128) || data.Length < 1 + count)
            {
                throw new InvalidDataException($"Invalid NLRI length for AFI {afi}.");
            }

            address.Clear();
            data.Slice(1, count).CopyTo(address);
            if (bits % 8 != 0)
            {
                address[count - 1] &= (byte)(0xff << (8 - bits % 8));
            }

            prefixes.Add(new IPNetwork(new IPAddress(afi == 1 ? address[..4] : address), bits));
            data = data[(1 + count)..];
        }

        return (hops, prefixes);
    }
}
