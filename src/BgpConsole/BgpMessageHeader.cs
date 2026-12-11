using System.Buffers.Binary;

namespace BgpConsole;

/// <summary>
/// The fixed BGP header, using the standard message size limit without Extended Messages.
/// </summary>
/// <param name="Length">Total message length in bytes, including the header.</param>
/// <param name="Type">Wire message type; the message handler interprets this value.</param>
public readonly record struct BgpMessageHeader(ushort Length, byte Type)
{
    /// <summary>
    /// Number of bytes occupied by the marker, length, and type.
    /// </summary>
    public const int Size = 19;

    /// <summary>
    /// Maximum total message length without the Extended Message capability.
    /// </summary>
    internal const int MaxLength = 4096;

    /// <summary>
    /// Reads the header without consuming or requiring the message payload.
    /// </summary>
    /// <param name="source">Bytes starting at the first marker octet.</param>
    /// <returns>The decoded length and message type.</returns>
    public static BgpMessageHeader Read(ReadOnlySpan<byte> source)
    {
        if (source.Length < Size)
        {
            throw new InvalidDataException("Incomplete BGP header: expected 19 bytes.");
        }

        if (source[..16].ContainsAnyExcept((byte)0xff))
        {
            throw new InvalidDataException("Invalid BGP marker: expected 16 FF octets.");
        }

        ushort length = BinaryPrimitives.ReadUInt16BigEndian(source[16..]);
        if (length is < Size or > MaxLength)
        {
            throw new InvalidDataException($"Invalid BGP message length: {length}.");
        }

        return new BgpMessageHeader(length, source[18]);
    }

    /// <summary>
    /// Writes only the fixed header, leaving space beyond it untouched.
    /// </summary>
    /// <param name="destination">Buffer with room for at least one header.</param>
    public void Write(Span<byte> destination)
    {
        if (Length is < Size or > MaxLength)
        {
            throw new InvalidOperationException($"Cannot encode BGP message length {Length}.");
        }

        if (destination.Length < Size)
        {
            throw new ArgumentException("A BGP header requires 19 bytes.", nameof(destination));
        }

        destination[..16].Fill(0xff);
        BinaryPrimitives.WriteUInt16BigEndian(destination[16..], Length);
        destination[18] = Type;
    }
}
