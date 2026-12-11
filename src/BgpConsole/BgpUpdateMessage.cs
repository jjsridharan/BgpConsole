using System.Buffers.Binary;

namespace BgpConsole;

/// <summary>
/// A standard UPDATE without ADD-PATH. IPv4 NLRI uses the classic sections;
/// IPv6 NLRI is carried inside MP_REACH and MP_UNREACH path attributes.
/// Attribute values are carried on the wire once for all announced prefixes.
/// </summary>
/// <param name="Withdrawn">Previously advertised prefixes to remove.</param>
/// <param name="Attributes">Shared path attributes, in wire order.</param>
/// <param name="Announced">Prefixes advertised with the shared attributes.</param>
public sealed record BgpUpdateMessage(IReadOnlyList<BgpIpv4Prefix> Withdrawn,
    IReadOnlyList<BgpPathAttribute> Attributes, IReadOnlyList<BgpIpv4Prefix> Announced)
{
    /// <summary>
    /// Maximum payload after the common header in a standard message.
    /// </summary>
    private const int MaxPayload = BgpMessageHeader.MaxLength - BgpMessageHeader.Size;

    /// <summary>
    /// Decodes section and element boundaries, without applying routing policy or interpreting attribute values.
    /// </summary>
    /// <param name="payload">One complete payload. Parsed attribute values borrow this memory.</param>
    /// <returns>The withdrawn prefixes, path attributes, and announced prefixes.</returns>
    public static BgpUpdateMessage Read(ReadOnlyMemory<byte> payload, BgpAddPathFamilies addPath = BgpAddPathFamilies.None)
    {
        if (payload.Length > MaxPayload)
        {
            throw new InvalidDataException("UPDATE exceeds the standard message size.");
        }

        var withdrawn = TakeSection(ref payload);
        var attributes = TakeSection(ref payload);
        List<BgpPathAttribute> parsed = [];
        while (!attributes.IsEmpty)
        {
            var attr = BgpPathAttribute.Read(attributes, out int consumed);
            parsed.Add(attr with { HasPathIdentifiers = UsesMpPathIds(attr, addPath) });
            attributes = attributes[consumed..];
        }

        bool ipv4 = (addPath & BgpAddPathFamilies.Ipv4) != 0;
        return new BgpUpdateMessage(ReadPrefixes(withdrawn.Span, ipv4), parsed, ReadPrefixes(payload.Span, ipv4));
    }

    /// <summary>
    /// Writes the UPDATE payload. Three empty sections encode the four-byte IPv4 End-of-RIB marker.
    /// </summary>
    /// <param name="destination">Caller-owned payload buffer. Discard its contents if encoding fails.</param>
    /// <returns>The number of payload bytes written, excluding the common header.</returns>
    public int Write(Span<byte> destination, BgpAddPathFamilies addPath = BgpAddPathFamilies.None)
    {
        if (destination.Length < 4)
        {
            throw new ArgumentException("UPDATE requires two 16-bit section lengths.", nameof(destination));
        }

        destination = destination[..Math.Min(destination.Length, MaxPayload)];
        int offset = 2;
        foreach (var prefix in Withdrawn)
        {
            offset += WritePrefix(prefix, destination[offset..^2], addPath);
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination, (ushort)(offset - 2));
        int attributesLengthOffset = offset;
        offset += 2;
        foreach (var attribute in Attributes)
        {
            bool emptyMpWithdrawal = attribute.Type == BgpPathAttributeType.MpUnreach && attribute.Value.Length == 3;
            if (!emptyMpWithdrawal && attribute.HasPathIdentifiers != UsesMpPathIds(attribute, addPath))
            {
                throw new InvalidDataException("MP NLRI path-ID encoding does not match the negotiated send direction.");
            }
            offset += attribute.Write(destination[offset..]);
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination[attributesLengthOffset..], (ushort)(offset - attributesLengthOffset - 2));
        foreach (var prefix in Announced)
        {
            offset += WritePrefix(prefix, destination[offset..], addPath);
        }

        return offset;
    }

    /// <summary>
    /// Takes a length-prefixed section without letting malformed elements consume the next section.
    /// </summary>
    /// <param name="remaining">Unconsumed payload bytes, advanced past the section on success.</param>
    /// <returns>The section without its two-byte length field.</returns>
    private static ReadOnlyMemory<byte> TakeSection(ref ReadOnlyMemory<byte> remaining)
    {
        if (remaining.Length < 2)
        {
            throw new InvalidDataException("Missing UPDATE section length.");
        }

        int length = BinaryPrimitives.ReadUInt16BigEndian(remaining.Span);
        if (length > remaining.Length - 2)
        {
            throw new InvalidDataException("UPDATE section length exceeds remaining payload.");
        }

        var section = remaining.Slice(2, length);
        remaining = remaining[(2 + length)..];
        return section;
    }

    /// <summary>
    /// Decodes the IPv4 prefixes within one bounded section.
    /// </summary>
    /// <param name="source">Either the withdrawn routes section or the trailing NLRI.</param>
    /// <returns>Prefixes in wire order.</returns>
    private static List<BgpIpv4Prefix> ReadPrefixes(ReadOnlySpan<byte> source, bool pathIds)
    {
        List<BgpIpv4Prefix> prefixes = [];
        while (!source.IsEmpty)
        {
            uint? id = null;
            if (pathIds)
            {
                if (source.Length < sizeof(uint))
                {
                    throw new InvalidDataException("Truncated IPv4 path identifier.");
                }
                id = BinaryPrimitives.ReadUInt32BigEndian(source);
                source = source[sizeof(uint)..];
            }
            prefixes.Add(BgpIpv4Prefix.Read(source, out int consumed) with { PathId = id });
            source = source[consumed..];
        }

        return prefixes;
    }

    /// <summary>
    /// Selects the path-ID mode by NLRI family, never by the next-hop family.
    /// </summary>
    private static bool UsesMpPathIds(BgpPathAttribute attr, BgpAddPathFamilies families)
    {
        return (attr.IsIpv4Unicast && (families & BgpAddPathFamilies.Ipv4) != 0) ||
            (attr.IsIpv6Unicast && (families & BgpAddPathFamilies.Ipv6) != 0);
    }

    /// <summary>
    /// Writes a classic IPv4 NLRI, prefixing the network-order ID only in negotiated mode.
    /// </summary>
    private static int WritePrefix(BgpIpv4Prefix prefix, Span<byte> destination, BgpAddPathFamilies families)
    {
        if ((families & BgpAddPathFamilies.Ipv4) != 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(destination, prefix.PathId ?? 0);
            return sizeof(uint) + prefix.Write(destination[sizeof(uint)..]);
        }
        if (prefix.PathId.HasValue)
        {
            throw new InvalidDataException("Cannot send an explicit IPv4 path identifier without ADD-PATH.");
        }
        return prefix.Write(destination);
    }
}
