using System.Globalization;
using System.Net;

namespace BgpConsole;

/// <summary>
/// Writes received IPv4 route changes, not a deduplicated routing table.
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
    internal static void Write(TextWriter writer, IPAddress peer, BgpUpdateMessage update)
    {
        string source = peer.ToString();
        foreach (var prefix in update.Withdrawn)
        {
            writer.WriteLine($"{source},withdraw,{FormatPrefix(prefix)},,,,");
        }

        if (update.Announced.Count != 0)
        {
            string nextHop = "", asPath = "", origin = "";
            var raw = new List<string>(update.Attributes.Count);
            foreach (var attribute in update.Attributes)
            {
                raw.Add($"{(byte)attribute.Flags:X2}:{(byte)attribute.Type:X2}:{Convert.ToHexString(attribute.Value.Span)}");
                switch (attribute.Type)
                {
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

            string attributes = $"{nextHop},{asPath},{origin},{string.Join(' ', raw)}";
            foreach (var prefix in update.Announced)
            {
                writer.WriteLine($"{source},announce,{FormatPrefix(prefix)},{attributes}");
            }
        }

        writer.Flush();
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
