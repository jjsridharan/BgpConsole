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
    /// Identifies IPv6-unicast MP advertisements, withdrawals and EOR without decoding their NLRI.
    /// </summary>
    internal bool HasIpv6Unicast
    {
        get
        {
            foreach (var attribute in Attributes)
            {
                if (attribute.IsIpv6Unicast)
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Maximum payload after the common header in a standard message.
    /// </summary>
    private const int MaxPayload = BgpMessageHeader.MaxLength - BgpMessageHeader.Size;

    /// <summary>
    /// Decodes section and element boundaries, without applying routing policy or interpreting attribute values.
    /// </summary>
    /// <param name="payload">One complete payload. Parsed attribute values borrow this memory.</param>
    /// <returns>The withdrawn prefixes, path attributes, and announced prefixes.</returns>
    public static BgpUpdateMessage Read(ReadOnlyMemory<byte> payload)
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
            parsed.Add(BgpPathAttribute.Read(attributes, out int consumed));
            attributes = attributes[consumed..];
        }

        return new BgpUpdateMessage(ReadPrefixes(withdrawn.Span), parsed, ReadPrefixes(payload.Span));
    }

    /// <summary>
    /// Writes the UPDATE payload. Three empty sections encode the four-byte IPv4 End-of-RIB marker.
    /// </summary>
    /// <param name="destination">Caller-owned payload buffer. Discard its contents if encoding fails.</param>
    /// <returns>The number of payload bytes written, excluding the common header.</returns>
    public int Write(Span<byte> destination)
    {
        if (destination.Length < 4)
        {
            throw new ArgumentException("UPDATE requires two 16-bit section lengths.", nameof(destination));
        }

        destination = destination[..Math.Min(destination.Length, MaxPayload)];
        int offset = 2;
        foreach (var prefix in Withdrawn)
        {
            offset += prefix.Write(destination[offset..^2]);
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination, (ushort)(offset - 2));
        int attributesLengthOffset = offset;
        offset += 2;
        foreach (var attribute in Attributes)
        {
            offset += attribute.Write(destination[offset..]);
        }

        BinaryPrimitives.WriteUInt16BigEndian(destination[attributesLengthOffset..], (ushort)(offset - attributesLengthOffset - 2));
        foreach (var prefix in Announced)
        {
            offset += prefix.Write(destination[offset..]);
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
    private static List<BgpIpv4Prefix> ReadPrefixes(ReadOnlySpan<byte> source)
    {
        List<BgpIpv4Prefix> prefixes = [];
        while (!source.IsEmpty)
        {
            prefixes.Add(BgpIpv4Prefix.Read(source, out int consumed));
            source = source[consumed..];
        }

        return prefixes;
    }
}
