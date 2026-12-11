using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace BgpConsole;

/// <summary>
/// Converts a CSV initial load into size-bounded IPv4 UPDATEs for an established two-octet-AS session.
/// </summary>
/// <param name="path">Route CSV to reopen for each session.</param>
public sealed class BgpRouteFileSource(string path)
{
    /// <summary>
    /// Reads from row one on each invocation. Only consecutive matching routes share an UPDATE.
    /// </summary>
    /// <param name="cancellationToken">Stops reading and batching for the current session.</param>
    /// <returns>Announcements in input order, suitable for <see cref="BgpPeerSessionManager.OutboundUpdates"/>.</returns>
    public async IAsyncEnumerable<BgpUpdateMessage> ReadUpdatesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        BgpRoute previous = default;
        BgpPathAttribute[] attributes = [];
        List<BgpIpv4Prefix> prefixes = [];
        int baseSize = 0;
        int size = 0;
        int row = 1;
        await foreach (var route in BgpRouteCsvReader.ReadAsync(path, cancellationToken))
        {
            row++;
            bool changed = attributes.Length == 0 || route.NextHop != previous.NextHop || route.Origin != previous.Origin ||
                !route.AsPath.Span.SequenceEqual(previous.AsPath.Span);
            if (prefixes.Count != 0 && (changed || size + route.Prefix.EncodedLength > BgpMessageHeader.MaxLength))
            {
                yield return new BgpUpdateMessage([], attributes, prefixes);
                prefixes = [];
                size = baseSize;
            }

            if (changed)
            {
                // Even without attribute headers, a path this large cannot fit one standard UPDATE.
                if (route.AsPath.Length > BgpMessageHeader.MaxLength / sizeof(ushort))
                {
                    throw new InvalidDataException($"{path}: row {row}: AS path exceeds the standard UPDATE size.");
                }

                attributes = EncodeAttributes(route);
                baseSize = BgpMessageHeader.Size + 4;
                foreach (var attribute in attributes)
                {
                    baseSize += attribute.EncodedLength;
                }

                size = baseSize;
                previous = route;
            }

            size += route.Prefix.EncodedLength;
            if (size > BgpMessageHeader.MaxLength)
            {
                throw new InvalidDataException($"{path}: row {row}: attributes and prefix exceed the standard UPDATE size.");
            }

            prefixes.Add(route.Prefix);
        }

        if (prefixes.Count != 0)
        {
            yield return new BgpUpdateMessage([], attributes, prefixes);
        }
    }

    /// <summary>
    /// Encodes shared attributes once per run of matching rows. Long sequences use multiple AS_SEQUENCE segments.
    /// </summary>
    /// <param name="route">First announcement with these attributes.</param>
    /// <returns>The ORIGIN, AS_PATH and NEXT_HOP in wire order.</returns>
    private static BgpPathAttribute[] EncodeAttributes(BgpRoute route)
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

        byte[] nextHop = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(nextHop, route.NextHop);
        const BgpPathAttributeFlags flags = BgpPathAttributeFlags.Transitive;
        return [
            new(flags, BgpPathAttributeType.Origin, new byte[] { (byte)route.Origin }),
            new(flags, BgpPathAttributeType.AsPath, pathBytes),
            new(flags, BgpPathAttributeType.NextHop, nextHop),
        ];
    }
}
