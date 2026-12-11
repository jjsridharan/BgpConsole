namespace BgpConsole;

/// <summary>
/// An IPv4 network prefix in the length-and-address format shared by BGP NLRI and withdrawals.
/// </summary>
public readonly record struct BgpIpv4Prefix
{
    /// <summary>
    /// Creates a canonical prefix by clearing all bits after the network length.
    /// </summary>
    /// <param name="address">IPv4 address as an unsigned integer, with the first octet in the high byte.</param>
    /// <param name="length">Number of network bits, from zero through 32.</param>
    public BgpIpv4Prefix(uint address, byte length)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, (byte)32);
        Length = length;
        Address = length == 0 ? 0 : address & (uint.MaxValue << (32 - length));
    }

    /// <summary>
    /// Gets the network address with host bits cleared.
    /// </summary>
    public uint Address { get; }

    /// <summary>
    /// Gets the number of significant address bits.
    /// </summary>
    public byte Length { get; }

    /// <summary>
    /// Optional per-NLRI path identifier. The enclosing UPDATE, not the bare prefix codec, writes this field.
    /// </summary>
    public uint? PathId { get; init; }

    /// <summary>
    /// Gets the space this prefix occupies in the NLRI section.
    /// </summary>
    internal int EncodedLength => WireSize(Length);

    /// <summary>
    /// Reads one prefix without consuming the following prefix.
    /// </summary>
    /// <param name="source">Wire bytes starting with a prefix length.</param>
    /// <param name="bytesConsumed">Number of bytes occupied by this prefix on success.</param>
    /// <returns>The decoded prefix, ignoring any padding bits in the last octet.</returns>
    public static BgpIpv4Prefix Read(ReadOnlySpan<byte> source, out int bytesConsumed)
    {
        if (source.IsEmpty || source[0] > 32)
        {
            throw new InvalidDataException("Expected an IPv4 prefix length between 0 and 32.");
        }

        byte length = source[0];
        int size = WireSize(length);
        if (source.Length < size)
        {
            throw new InvalidDataException($"Truncated IPv4 /{length} prefix: expected {size} bytes.");
        }

        uint address = 0;
        for (int i = 1; i < size; i++)
        {
            address |= (uint)source[i] << (32 - 8 * i);
        }

        bytesConsumed = size;
        return new BgpIpv4Prefix(address, length);
    }

    /// <summary>
    /// Writes one prefix in network byte order without allocating or modifying the remaining buffer.
    /// </summary>
    /// <param name="destination">Buffer starting at the next prefix's length octet.</param>
    /// <returns>The number of bytes written, including the length octet.</returns>
    public int Write(Span<byte> destination)
    {
        int size = WireSize(Length);
        if (destination.Length < size)
        {
            throw new ArgumentException($"IPv4 /{Length} prefix requires {size} bytes.", nameof(destination));
        }

        destination[0] = Length;
        for (int i = 1; i < size; i++)
        {
            destination[i] = (byte)(Address >> (32 - 8 * i));
        }

        return size;
    }

    /// <summary>
    /// Includes the length octet and rounds partial address octets up.
    /// </summary>
    /// <param name="length">Number of network bits.</param>
    /// <returns>Total encoded prefix size in bytes.</returns>
    private static int WireSize(byte length)
    {
        return 1 + (length + 7) / 8;
    }
}
