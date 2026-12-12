using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;

namespace BgpConsole;

/// <summary>
/// Converts a CSV initial load into size-bounded IPv4 or IPv6 UPDATEs for a two-octet-AS session.
/// </summary>
/// <param name="path">Route CSV to reopen for each session.</param>
/// <param name="internalPeer">Whether this load is intended for an iBGP session.</param>
public sealed class BgpRouteFileSource(string path, bool internalPeer = false)
{
    /// <summary>
    /// Parsed startup snapshot shared between CLI peers; each enumeration gets its own cursor.
    /// </summary>
    internal IReadOnlyList<(BgpRoute Route, (IPNetwork Prefix, IPAddress NextHop)? Mp)>? Snapshot { get; init; }

    /// <summary>
    /// Reads from row one on each invocation. Only consecutive matching routes share an UPDATE.
    /// </summary>
    /// <param name="cancellationToken">Stops reading and batching for the current session.</param>
    /// <returns>Announcements in input order, suitable for <see cref="BgpPeerSessionManager.OutboundUpdates"/>.</returns>
    public IAsyncEnumerable<BgpUpdateMessage> ReadUpdatesAsync(CancellationToken cancellationToken = default)
    {
        return ReadUpdatesAsync(BgpAddPathFamilies.None, cancellationToken);
    }

    /// <summary>
    /// Prepares frame-sized batches with the path-ID layout negotiated for this outbound session.
    /// </summary>
    /// <param name="families">Families requiring path identifiers.</param>
    /// <param name="cancellationToken">Stops this file replay.</param>
    /// <returns>Ordered route announcements.</returns>
    public async IAsyncEnumerable<BgpUpdateMessage> ReadUpdatesAsync(BgpAddPathFamilies families, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        BgpRoute previous = default;
        BgpPathAttribute[] attributes = [];
        List<BgpIpv4Prefix> prefixes = [];
        List<IPNetwork> mpPrefixes = [];
        List<uint>? mpIds = null;
        IPAddress? ipv6Hop = null;
        int mpLength = 21;
        int baseSize = 0;
        int size = 0;
        int row = 1;
        var rows = Snapshot?.ToAsyncEnumerable() ?? BgpRouteCsvReader.ReadAnnouncementsAsync(path, cancellationToken);
        await foreach (var (route, mp) in rows.WithCancellation(cancellationToken))
        {
            row++;
            bool changed = attributes.Length == 0 || !Equals(ipv6Hop, mp?.NextHop) ||
                (mpPrefixes.Count != 0 && mpPrefixes[0].BaseAddress.AddressFamily != mp?.Prefix.BaseAddress.AddressFamily) ||
                route.NextHop != previous.NextHop || route.Origin != previous.Origin ||
                !route.AsPath.Span.SequenceEqual(previous.AsPath.Span) ||
                (internalPeer && (route.LocalPref ?? BgpRoutePolicyAttributes.DefaultLocalPref) != (previous.LocalPref ?? BgpRoutePolicyAttributes.DefaultLocalPref)) ||
                !route.Communities.Span.SequenceEqual(previous.Communities.Span);
            int prefixSize = mp is { } entry ? 1 + (entry.Prefix.PrefixLength + 7) / 8 : route.Prefix.EncodedLength;
            var family = mp?.Prefix.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? BgpAddPathFamilies.Ipv6 : BgpAddPathFamilies.Ipv4;
            bool addPath = (families & family) != 0;
            if (!addPath && route.PathId.HasValue)
            {
                throw new InvalidDataException($"{path}: row {row}: explicit path_id requires negotiated {family} ADD-PATH send.");
            }
            if (addPath)
            {
                prefixSize += sizeof(uint);
            }
            bool extendsHeader = mp.HasValue && mpLength <= 255 && mpLength + prefixSize > 255;
            if ((prefixes.Count != 0 || mpPrefixes.Count != 0) &&
                (changed || size + prefixSize + (extendsHeader ? 1 : 0) > BgpMessageHeader.MaxLength))
            {
                yield return FinishBatch();
                prefixes = [];
                mpPrefixes = [];
                mpIds = null;
                mpLength = 21;
                size = baseSize;
            }

            if (changed)
            {
                // Even without attribute headers, a path this large cannot fit one standard UPDATE.
                if (route.AsPath.Length > BgpMessageHeader.MaxLength / sizeof(ushort))
                {
                    throw new InvalidDataException($"{path}: row {row}: AS path exceeds the standard UPDATE size.");
                }

                ipv6Hop = mp?.NextHop;
                attributes = EncodeAttributes(route, ipv6Hop is null, internalPeer);
                baseSize = BgpMessageHeader.Size + 4 + (ipv6Hop is null ? 0 : 3 + mpLength);
                foreach (var attribute in attributes)
                {
                    baseSize += attribute.EncodedLength;
                }

                size = baseSize;
                previous = route;
            }

            size += prefixSize;
            if (mp is { } network)
            {
                if (mpLength <= 255 && mpLength + prefixSize > 255)
                {
                    size++;
                }
                mpLength += prefixSize;
                mpPrefixes.Add(network.Prefix);
                if (addPath)
                {
                    (mpIds ??= []).Add(route.PathId ?? 0);
                }
            }
            else
            {
                prefixes.Add(route.Prefix with { PathId = addPath ? route.PathId ?? 0u : null });
            }
            if (size > BgpMessageHeader.MaxLength)
            {
                throw new InvalidDataException($"{path}: row {row}: attributes and prefix exceed the standard UPDATE size.");
            }

        }

        if (prefixes.Count != 0 || mpPrefixes.Count != 0)
        {
            yield return FinishBatch();
        }

        BgpUpdateMessage FinishBatch()
        {
            if (ipv6Hop is null)
            {
                return new([], attributes, prefixes);
            }
            var reach = mpPrefixes[0].BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                ? BgpIpv6Unicast.EncodeIpv4(mpPrefixes, ipv6Hop, mpIds) : BgpIpv6Unicast.Encode(mpPrefixes, ipv6Hop, mpIds);
            return new([], [reach, .. attributes], []);
        }
    }

    /// <summary>
    /// Encodes shared attributes once per run of matching rows. Long sequences use multiple AS_SEQUENCE segments.
    /// </summary>
    /// <param name="route">First announcement with these attributes.</param>
    /// <param name="classicNextHop">Include NEXT_HOP for classic IPv4 NLRI only.</param>
    /// <returns>The ORIGIN, AS_PATH and NEXT_HOP in wire order.</returns>
    /// <param name="internalPeer">Include LOCAL_PREF only for iBGP.</param>
    internal static BgpPathAttribute[] EncodeAttributes(BgpRoute route, bool classicNextHop, bool internalPeer)
    {
        var numbers = route.AsPath.Span;
        int segments = (numbers.Length + byte.MaxValue - 1) / byte.MaxValue;
        byte[] pathBytes = new byte[2 * segments + sizeof(ushort) * numbers.Length];
        int offset = 0;
        while (!numbers.IsEmpty)
        {
            int count = Math.Min(numbers.Length, byte.MaxValue);
            pathBytes[offset++] = (byte)BgpAsSegmentType.Sequence;
            pathBytes[offset++] = (byte)count;
            foreach (ushort number in numbers[..count])
            {
                BinaryPrimitives.WriteUInt16BigEndian(pathBytes.AsSpan(offset), number);
                offset += sizeof(ushort);
            }

            numbers = numbers[count..];
        }

        const BgpPathAttributeFlags flags = BgpPathAttributeFlags.Transitive;
        var origin = new BgpPathAttribute(flags, BgpPathAttributeType.Origin, new byte[] { (byte)route.Origin });
        var pathAttribute = new BgpPathAttribute(flags, BgpPathAttributeType.AsPath, pathBytes);
        var attributes = new BgpPathAttribute[2 + (classicNextHop ? 1 : 0) + (internalPeer ? 1 : 0) + (route.Communities.IsEmpty ? 0 : 1)];
        attributes[0] = origin;
        attributes[1] = pathAttribute;
        int index = 2;
        if (classicNextHop)
        {
            byte[] nextHop = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(nextHop, route.NextHop);
            attributes[index++] = new(flags, BgpPathAttributeType.NextHop, nextHop);
        }
        if (internalPeer)
        {
            attributes[index++] = BgpRoutePolicyAttributes.Preference(route.LocalPref ?? BgpRoutePolicyAttributes.DefaultLocalPref);
        }
        if (!route.Communities.IsEmpty)
        {
            attributes[index] = BgpRoutePolicyAttributes.Communities(route.Communities.Span);
        }
        return attributes;
    }
}
