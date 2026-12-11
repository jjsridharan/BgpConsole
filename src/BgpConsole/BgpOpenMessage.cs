using System.Buffers.Binary;

namespace BgpConsole;

/// <summary>
/// An advertised capability. Its meaning is interpreted by the session, not the OPEN codec.
/// </summary>
/// <param name="Code">Capability code as advertised on the wire.</param>
/// <param name="Value">Capability data, excluding the code and length octets.</param>
public readonly record struct BgpCapability(byte Code, ReadOnlyMemory<byte> Value);

/// <summary>
/// A BGP-4 OPEN payload using the standard one-octet optional parameters length.
/// </summary>
/// <param name="MyAs">Two-octet autonomous system number in the OPEN.</param>
/// <param name="HoldTime">Advertised hold time in seconds.</param>
/// <param name="Identifier">The speaker's unsigned 32-bit BGP identifier.</param>
/// <param name="Capabilities">Advertised capabilities, in wire order, before negotiation.</param>
public sealed record BgpOpenMessage(ushort MyAs, ushort HoldTime, uint Identifier, IReadOnlyList<BgpCapability> Capabilities)
{
    /// <summary>
    /// Size of the OPEN payload preceding the optional parameters.
    /// </summary>
    private const int FixedSize = 10;

    /// <summary>
    /// Optional parameter type containing one or more capability entries.
    /// </summary>
    private const byte CapabilityParameter = 2;

    /// <summary>
    /// Reads one complete OPEN payload. Capability data does not alias the input buffer.
    /// </summary>
    /// <param name="source">Exactly the OPEN payload, excluding the common BGP header.</param>
    /// <returns>The advertised session parameters and capabilities.</returns>
    public static BgpOpenMessage Read(ReadOnlySpan<byte> source)
    {
        if (source.Length < FixedSize || source.Length != FixedSize + source[9])
        {
            throw new InvalidDataException("OPEN payload length does not match the optional parameters length.");
        }

        if (source[0] != 4)
        {
            throw new InvalidDataException($"Unsupported BGP version: {source[0]}.");
        }

        List<BgpCapability> capabilities = [];
        var parameters = source[FixedSize..];
        while (!parameters.IsEmpty)
        {
            var value = ReadEntry(ref parameters, out byte type);
            if (type != CapabilityParameter || value.IsEmpty)
            {
                throw new InvalidDataException($"Unsupported or empty OPEN optional parameter: {type}.");
            }

            while (!value.IsEmpty)
            {
                var data = ReadEntry(ref value, out byte code);
                capabilities.Add(new BgpCapability(code, data.ToArray()));
            }
        }

        return new BgpOpenMessage(BinaryPrimitives.ReadUInt16BigEndian(source[1..]),
            BinaryPrimitives.ReadUInt16BigEndian(source[3..]), BinaryPrimitives.ReadUInt32BigEndian(source[5..]), capabilities);
    }

    /// <summary>
    /// Writes a BGP-4 OPEN payload, grouping the advertised capabilities into one optional parameter.
    /// </summary>
    /// <param name="destination">Buffer for the payload only, not the common BGP header.</param>
    /// <returns>The number of payload bytes written.</returns>
    public int Write(Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(Capabilities);
        int optionalLength = Capabilities.Count == 0 ? 0 : 2;
        foreach (var capability in Capabilities)
        {
            if (capability.Value.Length > byte.MaxValue - optionalLength - 2)
            {
                throw new InvalidOperationException("Capabilities exceed the standard OPEN optional parameters length.");
            }

            optionalLength += 2 + capability.Value.Length;
        }

        int length = FixedSize + optionalLength;
        if (destination.Length < length)
        {
            throw new ArgumentException($"OPEN payload requires {length} bytes.", nameof(destination));
        }

        destination[0] = 4;
        BinaryPrimitives.WriteUInt16BigEndian(destination[1..], MyAs);
        BinaryPrimitives.WriteUInt16BigEndian(destination[3..], HoldTime);
        BinaryPrimitives.WriteUInt32BigEndian(destination[5..], Identifier);
        destination[9] = (byte)optionalLength;
        if (optionalLength != 0)
        {
            destination[10] = CapabilityParameter;
            destination[11] = (byte)(optionalLength - 2);
            int offset = FixedSize + 2;
            foreach (var capability in Capabilities)
            {
                destination[offset++] = capability.Code;
                destination[offset++] = (byte)capability.Value.Length;
                capability.Value.Span.CopyTo(destination[offset..]);
                offset += capability.Value.Length;
            }
        }

        return length;
    }

    /// <summary>
    /// Takes one type-length-value entry without reading beyond its enclosing parameter.
    /// </summary>
    /// <param name="remaining">Unconsumed bytes, advanced past the entry on success.</param>
    /// <param name="type">The entry's parameter type or capability code.</param>
    /// <returns>The entry's value bytes.</returns>
    private static ReadOnlySpan<byte> ReadEntry(ref ReadOnlySpan<byte> remaining, out byte type)
    {
        if (remaining.Length < 2 || remaining[1] > remaining.Length - 2)
        {
            throw new InvalidDataException("Truncated OPEN parameter or capability.");
        }

        type = remaining[0];
        var value = remaining.Slice(2, remaining[1]);
        remaining = remaining[(2 + value.Length)..];
        return value;
    }
}
