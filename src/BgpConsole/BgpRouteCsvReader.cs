using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace BgpConsole;

/// <summary>
/// One initial IPv4 announcement. No local AS is implicitly prepended.
/// </summary>
/// <param name="Prefix">Canonical IPv4 network to advertise.</param>
/// <param name="NextHop">IPv4 next hop with the first octet in the high byte.</param>
/// <param name="AsPath">Two-octet AS sequence, leftmost first; owned by this row.</param>
/// <param name="Origin">Advertised ORIGIN value.</param>
public readonly record struct BgpRoute(BgpIpv4Prefix Prefix, uint NextHop, ReadOnlyMemory<ushort> AsPath, BgpOrigin Origin);

/// <summary>
/// Streams initial announcements from a four-column CSV file without opening a BGP connection.
/// </summary>
public static class BgpRouteCsvReader
{
    /// <summary>
    /// Column order for the initial announcement format.
    /// </summary>
    private static readonly string[] Columns = ["prefix", "next_hop", "as_path", "origin"];

    /// <summary>
    /// Reads the header and yields validated rows in file order. Each enumeration starts at the beginning.
    /// </summary>
    /// <param name="path">Path to the route CSV file.</param>
    /// <param name="cancellationToken">Stops enumeration and releases the file.</param>
    /// <returns>A stream of announcements; a malformed row throws rather than skipping routes.</returns>
    public static async IAsyncEnumerable<BgpRoute> ReadAsync(string path,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        int row = 1;
        await foreach (var record in ReadAnnouncementsAsync(path, cancellationToken))
        {
            row++;
            if (record.Mp is not null)
            {
                throw Error(path, row, 0, "multiprotocol route in a classic IPv4-only reader");
            }

            yield return record.Route;
        }
    }

    /// <summary>
    /// Reads both route families, sharing origin and AS_PATH parsing with the IPv4 API.
    /// </summary>
    /// <param name="path">Route file.</param>
    /// <param name="cancellationToken">Stops file I/O and enumeration.</param>
    /// <returns>Common route fields and, for MP rows, the NLRI network and IPv6 next hop.</returns>
    internal static async IAsyncEnumerable<(BgpRoute Route, (IPNetwork Prefix, IPAddress NextHop)? Mp)> ReadAnnouncementsAsync(
        string path, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int row = 0;
        await foreach (string line in File.ReadLinesAsync(path, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            row++;
            if (row == 1)
            {
                ReadHeader(line, path);
                continue;
            }

            yield return ReadRoute(line, path, row);
        }

        if (row == 0)
        {
            throw Error(path, 1, 0, "missing header");
        }
    }

    /// <summary>
    /// Requires the named columns in order before interpreting any data.
    /// </summary>
    /// <param name="line">Header line.</param>
    /// <param name="path">Source file for diagnostics.</param>
    private static void ReadHeader(ReadOnlySpan<char> line, string path)
    {
        for (int i = 0; i < Columns.Length; i++)
        {
            if (!Field(ref line, path, 1, i).SequenceEqual(Columns[i]))
            {
                throw Error(path, 1, i, $"expected header '{Columns[i]}'");
            }
        }
    }

    /// <summary>
    /// Converts the four fields without retaining the source line.
    /// </summary>
    /// <param name="line">One announcement record.</param>
    /// <param name="path">Source file for diagnostics.</param>
    /// <param name="row">One-based physical line number.</param>
    /// <returns>The typed route.</returns>
    private static (BgpRoute Route, (IPNetwork Prefix, IPAddress NextHop)? Mp) ReadRoute(ReadOnlySpan<char> line, string path, int row)
    {
        var cidr = Field(ref line, path, row, 0);
        int slash = cidr.IndexOf('/');
        var hopText = Field(ref line, path, row, 1);
        BgpIpv4Prefix prefix = default;
        uint nextHop = 0;
        (IPNetwork, IPAddress)? mp = null;
        if (cidr.Contains(':'))
        {
            if (slash < 0 || cidr.Contains('%') || !IPNetwork.TryParse(cidr, out var network) ||
                network.BaseAddress.AddressFamily != AddressFamily.InterNetworkV6)
            {
                throw Error(path, row, 0, "expected canonical IPv6 network and /0 through /128");
            }

            if (hopText.Contains('%') || !IPAddress.TryParse(hopText, out var hop) || hop.AddressFamily != AddressFamily.InterNetworkV6)
            {
                throw Error(path, row, 1, "expected IPv6 next hop");
            }

            mp = (network, hop);
        }
        else
        {
            if (slash < 0 || !TryAddress(cidr[..slash], out uint address) ||
                !byte.TryParse(cidr[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out byte length) || length > 32)
            {
                throw Error(path, row, 0, "expected dotted-decimal IPv4 network and /0 through /32");
            }
            prefix = new BgpIpv4Prefix(address, length);
            if (prefix.Address != address)
            {
                throw Error(path, row, 0, "network prefix has host bits set");
            }
            if (hopText.Contains(':') && !hopText.Contains('%') && IPAddress.TryParse(hopText, out var hop) &&
                hop.AddressFamily == AddressFamily.InterNetworkV6)
            {
                mp = (IPNetwork.Parse(cidr), hop);
            }
            else if (!TryAddress(hopText, out nextHop))
            {
                throw Error(path, row, 1, "expected IPv4 or IPv6 next hop");
            }
        }

        var sequence = Field(ref line, path, row, 2);
        var numbers = sequence.IsEmpty ? Array.Empty<ushort>() : new ushort[sequence.Count(' ') + 1];
        int count = 0;
        foreach (var range in sequence.Split(' '))
        {
            var item = sequence[range];
            if (item.IsEmpty)
            {
                continue;
            }

            if (!ushort.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out ushort number) || number == 0)
            {
                throw Error(path, row, 2, $"invalid two-octet ASN '{item}'");
            }

            numbers[count++] = number;
        }

        BgpOrigin origin = Field(ref line, path, row, 3) switch
        {
            "igp" => BgpOrigin.Igp,
            "egp" => BgpOrigin.Egp,
            "incomplete" => BgpOrigin.Incomplete,
            _ => throw Error(path, row, 3, "expected igp, egp, or incomplete"),
        };
        return (new BgpRoute(prefix, nextHop, numbers.AsMemory(0, count), origin), mp);
    }

    /// <summary>
    /// Reads one optionally quoted field. None of the four field grammars admits embedded commas, quotes or newlines.
    /// </summary>
    /// <param name="line">Unconsumed row text, advanced past the delimiter.</param>
    /// <param name="path">Source file.</param>
    /// <param name="row">One-based line number.</param>
    /// <param name="column">Zero-based expected column.</param>
    /// <returns>Trimmed field text without enclosing quotes.</returns>
    private static ReadOnlySpan<char> Field(ref ReadOnlySpan<char> line, string path, int row, int column)
    {
        int comma = line.IndexOf(',');
        if (comma < 0 && column < Columns.Length - 1)
        {
            throw Error(path, row, column + 1, "missing field");
        }

        if (comma >= 0 && column == Columns.Length - 1)
        {
            throw Error(path, row, column, "unexpected extra field after origin");
        }

        var text = (comma < 0 ? line : line[..comma]).Trim();
        line = comma < 0 ? default : line[(comma + 1)..];
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            text = text[1..^1].Trim();
        }

        if (text.Contains('"'))
        {
            throw Error(path, row, column, "invalid quoted field");
        }

        return text;
    }

    /// <summary>
    /// Parses exactly four decimal octets rather than accepting abbreviated or hexadecimal addresses.
    /// </summary>
    /// <param name="text">IPv4 address text.</param>
    /// <param name="address">Packed IPv4 address on success.</param>
    /// <returns>True for an unambiguous dotted-decimal address.</returns>
    private static bool TryAddress(ReadOnlySpan<char> text, out uint address)
    {
        address = 0;
        int count = 0;
        foreach (var range in text.Split('.'))
        {
            var octet = text[range];
            if (++count > 4 || (octet.Length > 1 && octet[0] == '0') ||
                !byte.TryParse(octet, NumberStyles.None, CultureInfo.InvariantCulture, out byte value))
            {
                return false;
            }

            address = (address << 8) | value;
        }

        return count == 4;
    }

    /// <summary>
    /// Identifies the input location that prevents completing the route load.
    /// </summary>
    /// <param name="path">Source file.</param>
    /// <param name="row">One-based line number.</param>
    /// <param name="column">Zero-based expected column.</param>
    /// <param name="reason">Validation failure.</param>
    /// <returns>An error suitable for reporting to the operator.</returns>
    private static InvalidDataException Error(string path, int row, int column, string reason)
    {
        return new InvalidDataException($"{path}: row {row}, column {column + 1} ({Columns[column]}): {reason}.");
    }
}
