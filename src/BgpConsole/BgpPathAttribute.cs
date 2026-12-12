using System.Buffers.Binary;

namespace BgpConsole;

/// <summary>
/// Flags in a BGP path attribute's first octet.
/// </summary>
[Flags]
public enum BgpPathAttributeFlags : byte
{
    ExtendedLength = 0x10,
    Partial = 0x20,
    Transitive = 0x40,
    Optional = 0x80,
}

/// <summary>
/// Attribute types used by a basic IPv4 announcement. Other wire codes can still be represented.
/// </summary>
public enum BgpPathAttributeType : byte
{
    Origin = 1,
    AsPath = 2,
    NextHop = 3,
    LocalPreference = 5,
    Communities = 8,
    MpReach = 14,
    MpUnreach = 15,
}

/// <summary>
/// The wire envelope for one path attribute; interpreting its value belongs to the attribute type.
/// </summary>
/// <param name="Flags">Wire flags, including the length encoding.</param>
/// <param name="Type">Attribute type code.</param>
/// <param name="Value">Raw value bytes without the attribute header.</param>
public readonly record struct BgpPathAttribute(BgpPathAttributeFlags Flags, BgpPathAttributeType Type, ReadOnlyMemory<byte> Value)
{
    /// <summary>
    /// Indicates that the embedded MP NLRI includes path identifiers. Never inferred from the payload bytes.
    /// </summary>
    public bool HasPathIdentifiers { get; init; }

    /// <summary>
    /// Whether this attribute carries IPv6-unicast MP NLRI (AFI 2, SAFI 1).
    /// </summary>
    internal bool IsIpv6Unicast => IsMpUnicast(BgpAfi.Ipv6);

    /// <summary>
    /// Whether this MP attribute carries IPv4 unicast NLRI.
    /// </summary>
    internal bool IsIpv4Unicast => IsMpUnicast(BgpAfi.Ipv4);

    /// <summary>
    /// Checks the MP attribute type and the AFI/SAFI preceding its NLRI.
    /// </summary>
    /// <param name="afi">Expected NLRI address family.</param>
    /// <returns>Whether this is an MP unicast attribute for that family.</returns>
    internal bool IsMpUnicast(BgpAfi afi)
    {
        return Type is BgpPathAttributeType.MpReach or BgpPathAttributeType.MpUnreach &&
            Value.Length >= 3 && BinaryPrimitives.ReadUInt16BigEndian(Value.Span) == (ushort)afi &&
            (BgpSafi)Value.Span[2] == BgpSafi.Unicast;
    }

    /// <summary>
    /// Gets the encoded length including the flags, type and length field.
    /// </summary>
    internal int EncodedLength => Value.Length + (UsesExtendedLength ? 4 : 3);

    /// <summary>
    /// Gets whether the wire length occupies two octets.
    /// </summary>
    private bool UsesExtendedLength => Value.Length > byte.MaxValue || (Flags & BgpPathAttributeFlags.ExtendedLength) != 0;

    /// <summary>
    /// Reads one attribute without copying its value.
    /// </summary>
    /// <param name="source">Remaining bytes of the UPDATE's path attributes section, excluding NLRI.
    /// The returned value borrows this memory; copy it before reusing the receive buffer if retaining it.</param>
    /// <param name="bytesConsumed">Header and value size on success.</param>
    /// <returns>The attribute, preserving unknown type codes and flags.</returns>
    public static BgpPathAttribute Read(ReadOnlyMemory<byte> source, out int bytesConsumed)
    {
        var bytes = source.Span;
        if (bytes.Length < 3)
        {
            throw new InvalidDataException("Truncated path attribute header.");
        }

        var flags = (BgpPathAttributeFlags)bytes[0];
        bool extended = (flags & BgpPathAttributeFlags.ExtendedLength) != 0;
        int headerSize = extended ? 4 : 3;
        if (bytes.Length < headerSize)
        {
            throw new InvalidDataException("Truncated extended path attribute length.");
        }

        int length = extended ? BinaryPrimitives.ReadUInt16BigEndian(bytes[2..]) : bytes[2];
        if (length > bytes.Length - headerSize)
        {
            throw new InvalidDataException("Path attribute value extends beyond the attributes section.");
        }

        bytesConsumed = headerSize + length;
        return new BgpPathAttribute(flags, (BgpPathAttributeType)bytes[1], source.Slice(headerSize, length));
    }

    /// <summary>
    /// Writes one attribute, using an extended length when requested or required.
    /// </summary>
    /// <param name="destination">Buffer starting at the attribute's flags octet.</param>
    /// <returns>The number of bytes written, including the attribute header.</returns>
    public int Write(Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Value.Length, ushort.MaxValue);
        bool extended = UsesExtendedLength;
        int headerSize = extended ? 4 : 3;
        int size = headerSize + Value.Length;
        if (destination.Length < size)
        {
            throw new ArgumentException($"Path attribute requires {size} bytes.", nameof(destination));
        }

        destination[0] = (byte)(extended ? Flags | BgpPathAttributeFlags.ExtendedLength : Flags);
        destination[1] = (byte)Type;
        if (extended)
        {
            BinaryPrimitives.WriteUInt16BigEndian(destination[2..], (ushort)Value.Length);
        }
        else
        {
            destination[2] = (byte)Value.Length;
        }

        Value.Span.CopyTo(destination[headerSize..]);
        return size;
    }
}
