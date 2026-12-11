using System.Buffers.Binary;
using System.Net;

namespace BgpConsole;

/// <summary>
/// BGP ORIGIN values, independent of the protocol used to transport the UPDATE.
/// </summary>
public enum BgpOrigin : byte
{
    Igp = 0,
    Egp = 1,
    Incomplete = 2,
}

/// <summary>
/// Segment kinds in a basic two-octet AS_PATH.
/// </summary>
public enum BgpAsSegmentType : byte
{
    Set = 1,
    Sequence = 2,
}

/// <summary>
/// One decoded AS_PATH segment, retaining the segment boundary and wire order.
/// </summary>
/// <param name="Type">Whether the AS numbers represent an unordered set or an ordered sequence.</param>
/// <param name="AsNumbers">AS numbers decoded from this segment, independent of the receive buffer.</param>
public readonly record struct BgpAsSegment(BgpAsSegmentType Type, ReadOnlyMemory<ushort> AsNumbers);

/// <summary>
/// Decodes the well-known attributes of a basic IPv4-unicast announcement on demand.
/// </summary>
public static class BgpPathAttributeValues
{
    /// <summary>
    /// Reads the single-octet route origin.
    /// </summary>
    /// <param name="attribute">An ORIGIN attribute.</param>
    /// <returns>The advertised origin.</returns>
    public static BgpOrigin ReadOrigin(this BgpPathAttribute attribute)
    {
        var value = RequireValue(attribute, BgpPathAttributeType.Origin);
        if (value.Length != 1 || value[0] > (byte)BgpOrigin.Incomplete)
        {
            throw new InvalidDataException("ORIGIN must contain one octet with value 0, 1, or 2.");
        }

        return (BgpOrigin)value[0];
    }

    /// <summary>
    /// Reads an IPv4 next hop without applying routing policy or checking reachability.
    /// </summary>
    /// <param name="attribute">A NEXT_HOP attribute.</param>
    /// <returns>The advertised IPv4 address.</returns>
    public static IPAddress ReadNextHop(this BgpPathAttribute attribute)
    {
        var value = RequireValue(attribute, BgpPathAttributeType.NextHop);
        if (value.Length != 4)
        {
            throw new InvalidDataException("IPv4 NEXT_HOP must contain four octets.");
        }

        return new IPAddress(value);
    }

    /// <summary>
    /// Reads a path from a session using two-octet AS numbers. An empty path has no segments.
    /// </summary>
    /// <param name="attribute">An AS_PATH attribute from a two-octet-AS session.</param>
    /// <returns>The segments in wire order, without flattening sets into sequences.</returns>
    public static IReadOnlyList<BgpAsSegment> ReadTwoOctetAsPath(this BgpPathAttribute attribute)
    {
        var remaining = RequireValue(attribute, BgpPathAttributeType.AsPath);
        List<BgpAsSegment> segments = [];
        while (!remaining.IsEmpty)
        {
            if (remaining.Length < 2)
            {
                throw new InvalidDataException("Truncated AS_PATH segment header.");
            }

            var type = (BgpAsSegmentType)remaining[0];
            int count = remaining[1];
            if (type is not (BgpAsSegmentType.Set or BgpAsSegmentType.Sequence) || count == 0)
            {
                throw new InvalidDataException($"Invalid AS_PATH segment type {(byte)type} or AS count {count}.");
            }

            remaining = remaining[2..];
            if (remaining.Length < count * sizeof(ushort))
            {
                throw new InvalidDataException("AS_PATH segment contains fewer AS numbers than declared.");
            }

            ushort[] numbers = new ushort[count];
            for (int i = 0; i < count; i++)
            {
                numbers[i] = BinaryPrimitives.ReadUInt16BigEndian(remaining);
                remaining = remaining[sizeof(ushort)..];
            }

            segments.Add(new BgpAsSegment(type, numbers));
        }

        return segments;
    }

    /// <summary>
    /// Checks the type and well-known transitive flags; length encoding does not affect the value.
    /// </summary>
    /// <param name="attribute">Decoded wire envelope.</param>
    /// <param name="expected">Type understood by the calling decoder.</param>
    /// <returns>The borrowed value bytes.</returns>
    private static ReadOnlySpan<byte> RequireValue(BgpPathAttribute attribute, BgpPathAttributeType expected)
    {
        if (attribute.Type != expected)
        {
            throw new ArgumentException($"Expected {expected}, received {attribute.Type}.", nameof(attribute));
        }

        const BgpPathAttributeFlags semanticFlags = BgpPathAttributeFlags.Optional | BgpPathAttributeFlags.Transitive | BgpPathAttributeFlags.Partial;
        if ((attribute.Flags & semanticFlags) != BgpPathAttributeFlags.Transitive)
        {
            throw new InvalidDataException($"Invalid flags for well-known transitive attribute {expected}.");
        }

        return attribute.Value.Span;
    }
}
