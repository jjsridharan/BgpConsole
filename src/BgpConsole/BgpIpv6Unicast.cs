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
        return Offers(local) && Offers(peer);

        static bool Offers(BgpOpenMessage open)
        {
            foreach (var cap in open.Capabilities)
            {
                var bytes = cap.Value.Span;
                if (cap.Code == 1 && bytes.Length == 4 && bytes[0] == 0 && bytes[1] == 2 && bytes[3] == 1)
                {
                    return true;
                }
            }

            return false;
        }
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
        if (nextHop is not null && nextHop.AddressFamily != AddressFamily.InterNetworkV6)
        {
            throw new ArgumentException("Expected an IPv6 next hop.", nameof(nextHop));
        }

        int size = nextHop is null ? 3 : 21;
        foreach (var prefix in prefixes)
        {
            if (prefix.BaseAddress.AddressFamily != AddressFamily.InterNetworkV6)
            {
                throw new ArgumentException("Expected an IPv6 network.", nameof(prefixes));
            }
            size = checked(size + 1 + (prefix.PrefixLength + 7) / 8);
        }

        byte[] value = new byte[size];
        value[1] = 2;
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
        var data = attribute.Value.Span;
        if (attribute.Type is not (BgpPathAttributeType.MpReach or BgpPathAttributeType.MpUnreach) ||
            (attribute.Flags & (BgpPathAttributeFlags.Optional | BgpPathAttributeFlags.Transitive | BgpPathAttributeFlags.Partial)) != BgpPathAttributeFlags.Optional ||
            data.Length < 3 || data[0] != 0 || data[1] != 2 || data[2] != 1)
        {
            throw new InvalidDataException("Expected IPv6-unicast MP_REACH or MP_UNREACH.");
        }

        data = data[3..];
        IPAddress[] hops = [];
        if (attribute.Type == BgpPathAttributeType.MpReach)
        {
            if (data.Length < 1 || data[0] is not (16 or 32) || data.Length < 2 + data[0])
            {
                throw new InvalidDataException("Invalid MP_REACH IPv6 next-hop length.");
            }

            hops = data[0] == 16 ? [new(data.Slice(1, 16))] : [new(data.Slice(1, 16)), new(data.Slice(17, 16))];
            data = data[(2 + data[0])..];
        }

        List<IPNetwork> prefixes = [];
        Span<byte> address = stackalloc byte[16];
        while (!data.IsEmpty)
        {
            int bits = data[0];
            int count = (bits + 7) / 8;
            if (bits > 128 || data.Length < 1 + count)
            {
                throw new InvalidDataException("Invalid IPv6 NLRI length.");
            }

            address.Clear();
            data.Slice(1, count).CopyTo(address);
            if (bits % 8 != 0)
            {
                address[count - 1] &= (byte)(0xff << (8 - bits % 8));
            }

            prefixes.Add(new IPNetwork(new IPAddress(address), bits));
            data = data[(1 + count)..];
        }

        return (hops, prefixes);
    }
}
