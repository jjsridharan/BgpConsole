using System.Buffers.Binary;

namespace BgpConsole;

/// <summary>
/// Unicast families using path identifiers in one direction on one session.
/// </summary>
[Flags]
public enum BgpAddPathFamilies
{
    None = 0,
    Ipv4 = 1,
    Ipv6 = 2,
}

/// <summary>
/// RFC 7911 send/receive octet, from the advertising speaker's perspective.
/// </summary>
[Flags]
internal enum BgpAddPathMode : byte
{
    None = 0,
    Receive = 1,
    Send = 2,
    Both = Receive | Send,
}

/// <summary>
/// Per-OPEN ADD-PATH offers, kept separate from locally negotiated permissions.
/// </summary>
internal readonly record struct BgpAddPath(BgpAddPathFamilies Send, BgpAddPathFamilies Receive)
{
    /// <summary>
    /// Reads four-octet capability tuples; unrelated families do not enable unicast.
    /// </summary>
    /// <param name="open">OPEN from one speaker.</param>
    /// <returns>Directions offered by that speaker.</returns>
    internal static BgpAddPath Offers(BgpOpenMessage open)
    {
        BgpAddPathFamilies send = default, receive = default, seen = default;
        foreach (var cap in open.Capabilities)
        {
            if ((BgpCapabilityCode)cap.Code != BgpCapabilityCode.AddPath)
            {
                continue;
            }
            var data = cap.Value.Span;
            if (data.IsEmpty || data.Length % 4 != 0)
            {
                throw new InvalidDataException("ADD-PATH requires complete AFI/SAFI/direction tuples.");
            }
            while (!data.IsEmpty)
            {
                var family = (BgpAfi)BinaryPrimitives.ReadUInt16BigEndian(data) switch
                {
                    BgpAfi.Ipv4 => BgpAddPathFamilies.Ipv4,
                    BgpAfi.Ipv6 => BgpAddPathFamilies.Ipv6,
                    _ => BgpAddPathFamilies.None,
                };
                var safi = (BgpSafi)data[2];
                var mode = (BgpAddPathMode)data[3];
                data = data[4..];
                if (mode is not (BgpAddPathMode.Send or BgpAddPathMode.Receive or BgpAddPathMode.Both))
                {
                    throw new InvalidDataException("Invalid ADD-PATH direction.");
                }
                if (safi != BgpSafi.Unicast || family == BgpAddPathFamilies.None)
                {
                    continue;
                }
                if ((seen & family) != 0)
                {
                    throw new InvalidDataException($"Duplicate ADD-PATH tuple for {family} unicast.");
                }
                seen |= family;
                if ((mode & BgpAddPathMode.Send) != 0)
                {
                    send |= family;
                }
                if ((mode & BgpAddPathMode.Receive) != 0)
                {
                    receive |= family;
                }
            }
        }
        return new(send, receive);
    }

    /// <summary>
    /// Computes the two independent directions from the current OPEN pair.
    /// </summary>
    /// <param name="local">Local OPEN.</param>
    /// <param name="remote">Remote OPEN.</param>
    /// <returns>Families using path IDs when sending and receiving respectively.</returns>
    internal static BgpAddPath Negotiate(BgpOpenMessage local, BgpOpenMessage remote)
    {
        var ours = Offers(local);
        var theirs = Offers(remote);
        return new(ours.Send & theirs.Receive, ours.Receive & theirs.Send);
    }
}
