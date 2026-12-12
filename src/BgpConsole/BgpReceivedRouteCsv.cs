using System.Globalization;
using System.Buffers.Binary;
using System.Net;

namespace BgpConsole;

/// <summary>
/// Writes received IPv4 and IPv6 route changes, not a deduplicated routing table.
/// </summary>
internal static class BgpReceivedRouteCsv
{
    /// <summary>
    /// Output schema. Raw attributes preserve wire details even for unrecognized types.
    /// </summary>
    internal const string Header = "peer,action,prefix,next_hop,as_path,origin,attributes_hex";

    /// <summary>
    /// Writes withdrawals then announcements in wire order and makes the batch visible to live readers.
    /// </summary>
    /// <param name="writer">Caller-owned CSV writer.</param>
    /// <param name="peer">Source peer's transport address.</param>
    /// <param name="update">One received UPDATE; borrowed bytes are consumed before returning.</param>
    internal static void Write(TextWriter writer, IPAddress peer, BgpUpdateMessage update, bool includePathId)
    {
        string source = peer.ToString();
        foreach (var prefix in update.Withdrawn)
        {
            writer.WriteLine($"{source},withdraw,{FormatPrefix(prefix)},,,,{Suffix(prefix.PathId)},,");
        }

        List<IPNetwork>? mpAnnounced = null;
        List<uint>? mpIds = null;
        string mpHop = "";
        foreach (var attr in update.Attributes)
        {
            if (!attr.IsIpv6Unicast && !attr.IsIpv4Unicast)
            {
                continue;
            }

            var (hops, networks, ids) = BgpIpv6Unicast.DecodePaths(attr);
            if (attr.Type == BgpPathAttributeType.MpUnreach)
            {
                for (int i = 0; i < networks.Count; i++)
                {
                    writer.WriteLine($"{source},withdraw,{networks[i]},,,,{Suffix(ids?[i])},,");
                }
            }
            else
            {
                mpAnnounced = networks;
                mpIds = ids;
                mpHop = string.Join<IPAddress>(' ', hops);
            }
        }

        if (update.Announced.Count != 0 || mpAnnounced is { Count: > 0 })
        {
            string nextHop = "", asPath = "", origin = "", localPref = "", communities = "";
            var raw = new List<string>(update.Attributes.Count);
            foreach (var attribute in update.Attributes)
            {
                raw.Add($"{(byte)attribute.Flags:X2}:{(byte)attribute.Type:X2}:{Convert.ToHexString(attribute.Value.Span)}");
                switch (attribute.Type)
                {
                    case BgpPathAttributeType.LocalPreference:
                        if (attribute.Value.Length != sizeof(uint))
                        {
                            throw new InvalidDataException("LOCAL_PREF requires four octets.");
                        }
                        localPref = BinaryPrimitives.ReadUInt32BigEndian(attribute.Value.Span).ToString(CultureInfo.InvariantCulture);
                        break;
                    case BgpPathAttributeType.Communities:
                        var bytes = attribute.Value.Span;
                        if (bytes.IsEmpty || bytes.Length % sizeof(uint) != 0)
                        {
                            throw new InvalidDataException("COMMUNITIES requires one or more four-octet values.");
                        }
                        var formatted = new List<string>(bytes.Length / sizeof(uint));
                        while (!bytes.IsEmpty)
                        {
                            formatted.Add(FormattableString.Invariant($"{BinaryPrimitives.ReadUInt16BigEndian(bytes)}:{BinaryPrimitives.ReadUInt16BigEndian(bytes[2..])}"));
                            bytes = bytes[sizeof(uint)..];
                        }
                        communities = string.Join(' ', formatted);
                        break;
                    case BgpPathAttributeType.Origin:
                        origin = attribute.ReadOrigin().ToString().ToLowerInvariant();
                        break;
                    case BgpPathAttributeType.NextHop:
                        nextHop = attribute.ReadNextHop().ToString();
                        break;
                    case BgpPathAttributeType.AsPath:
                        var segments = new List<string>();
                        foreach (var segment in attribute.ReadTwoOctetAsPath())
                        {
                            string numbers = string.Join(' ', segment.AsNumbers.ToArray());
                            segments.Add(segment.Type == BgpAsSegmentType.Set ? $"{{{numbers}}}" : numbers);
                        }

                        asPath = string.Join(' ', segments);
                        break;
                }
            }

            string attributes = $"{asPath},{origin},{string.Join(' ', raw)}";
            if (mpAnnounced is not null)
            {
                for (int i = 0; i < mpAnnounced.Count; i++)
                {
                    writer.WriteLine($"{source},announce,{mpAnnounced[i]},{mpHop},{attributes}{Suffix(mpIds?[i])},{localPref},{communities}");
                }
            }
            foreach (var prefix in update.Announced)
            {
                writer.WriteLine($"{source},announce,{FormatPrefix(prefix)},{nextHop},{attributes}{Suffix(prefix.PathId)},{localPref},{communities}");
            }
        }

        writer.Flush();

        string Suffix(uint? id)
        {
            return includePathId ? "," + id?.ToString(CultureInfo.InvariantCulture) : "";
        }
    }

    /// <summary>
    /// Formats a canonical network-order address as IPv4 CIDR.
    /// </summary>
    /// <param name="prefix">Decoded prefix.</param>
    /// <returns>Dotted-decimal network and length.</returns>
    private static string FormatPrefix(BgpIpv4Prefix prefix)
    {
        uint ip = prefix.Address;
        return string.Create(CultureInfo.InvariantCulture, $"{ip >> 24}.{(ip >> 16) & 255}.{(ip >> 8) & 255}.{ip & 255}/{prefix.Length}");
    }
}
