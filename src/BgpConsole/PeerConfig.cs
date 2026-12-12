using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BgpConsole;

/// <summary>
/// JSON configuration for one peer. Transport addresses are separate from the IPv4-format router ID.
/// </summary>
/// <param name="LocalAddress">Explicit local bind address.</param>
/// <param name="PeerAddress">Remote peer address.</param>
/// <param name="LocalAs">Local two-octet AS.</param>
/// <param name="PeerAs">Expected remote two-octet AS.</param>
/// <param name="RouterId">Nonzero BGP identifier in dotted-decimal notation.</param>
/// <param name="ListenPort">Local port; zero requests an ephemeral port.</param>
/// <param name="PeerPort">Remote TCP port.</param>
/// <param name="HoldTimeSeconds">Proposed hold time.</param>
/// <param name="Passive">Disable outbound TCP attempts.</param>
/// <param name="Capabilities">Named OPEN capabilities. Omit for a plain BGP-4 OPEN.</param>
/// <param name="Name">Unique peer name used in diagnostics and command readiness events.</param>
/// <param name="Routes">Route CSV path, relative to the configuration file.</param>
/// <param name="Output">Optional per-peer receive dump path, relative to the configuration file.</param>
internal sealed record PeerConfig(string Name, string Routes, string LocalAddress, string PeerAddress, ushort LocalAs, ushort PeerAs,
    string RouterId, int ListenPort = 179, int PeerPort = 179, ushort HoldTimeSeconds = 90,
    bool Passive = false, string[]? Capabilities = null, PeerConfig.AddPathConfig? AddPath = null, BgpEndOfRib? EndOfRib = null, string? Output = null)
{
    /// <summary>
    /// Reads a case-sensitive camelCase config, rejecting typos and omitted required fields.
    /// </summary>
    /// <param name="path">Source JSON file.</param>
    /// <param name="token">Cancels config I/O.</param>
    /// <returns>The configuration, before protocol validation.</returns>
    internal static async Task<PeerConfig[]> LoadAsync(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
        };
        var peers = await JsonSerializer.DeserializeAsync<PeerConfig[]>(file, options, token);
        if (peers is not { Length: > 0 } || peers.Any(p => p is null))
        {
            throw new InvalidDataException("Expected a nonempty array of peer configurations.");
        }
        return peers;
    }

    /// <summary>
    /// Validates endpoints and OPEN settings before opening any sockets.
    /// </summary>
    /// <returns>Local listener endpoint, remote peer endpoint, and the local OPEN message.</returns>
    internal (IPEndPoint Local, IPEndPoint Peer, BgpOpenMessage Open) Resolve()
    {
        var local = ParseAddress(LocalAddress, "localAddress");
        EndOfRib?.Validate();
        var peer = ParseAddress(PeerAddress, "peerAddress");
        var id = ParseAddress(RouterId, "routerId");
        if (local.AddressFamily != peer.AddressFamily || peer.Equals(IPAddress.Any) || peer.Equals(IPAddress.IPv6Any))
        {
            throw new InvalidDataException("peerAddress must be a specific address of the same family as localAddress.");
        }

        if (id.AddressFamily != AddressFamily.InterNetwork || id.Equals(IPAddress.Any))
        {
            throw new InvalidDataException("routerId must be a nonzero dotted-decimal IPv4 identifier.");
        }

        if (ListenPort is < 0 or > 65535 || PeerPort is < 1 or > 65535 || LocalAs == 0 || PeerAs == 0 || HoldTimeSeconds is 1 or 2)
        {
            throw new InvalidDataException("Expected listenPort 0-65535, peerPort and AS numbers 1-65535, and holdTimeSeconds zero or at least three.");
        }

        List<BgpCapability> capabilities = [];
        HashSet<string> seen = [];
        foreach (string name in Capabilities ?? [])
        {
            if (!seen.Add(name))
            {
                throw new InvalidDataException($"Duplicate capability '{name}'.");
            }

            switch (name)
            {
                case "ipv4-unicast":
                    capabilities.Add(UnicastCapability(BgpAfi.Ipv4));
                    break;
                case "ipv6-unicast":
                    capabilities.Add(UnicastCapability(BgpAfi.Ipv6));
                    break;
                case "extended-next-hop":
                    byte[] tuple = new byte[6];
                    BinaryPrimitives.WriteUInt16BigEndian(tuple, (ushort)BgpAfi.Ipv4);
                    BinaryPrimitives.WriteUInt16BigEndian(tuple.AsSpan(2), (ushort)BgpSafi.Unicast);
                    BinaryPrimitives.WriteUInt16BigEndian(tuple.AsSpan(4), (ushort)BgpAfi.Ipv6);
                    capabilities.Add(new((byte)BgpCapabilityCode.ExtendedNextHop, tuple));
                    break;
                default:
                    throw new InvalidDataException($"Unsupported capability '{name}'. Supported: ipv4-unicast, ipv6-unicast, extended-next-hop.");
            }
        }
        if (seen.Contains("extended-next-hop") && !seen.Contains("ipv4-unicast"))
        {
            throw new InvalidDataException("extended-next-hop requires ipv4-unicast (MP IPv4 NLRI).");
        }

        if (AddPath is not null)
        {
            var tuples = new List<byte>(8);
            AppendMode(BgpAfi.Ipv4, AddPath.Ipv4);
            AppendMode(BgpAfi.Ipv6, AddPath.Ipv6);
            if (tuples.Count != 0)
            {
                capabilities.Add(new((byte)BgpCapabilityCode.AddPath, tuples.ToArray()));
            }

            void AppendMode(BgpAfi afi, string direction)
            {
                var mode = direction switch
                {
                    "none" => BgpAddPathMode.None,
                    "send" => BgpAddPathMode.Send,
                    "receive" => BgpAddPathMode.Receive,
                    "both" => BgpAddPathMode.Both,
                    _ => throw new InvalidDataException($"Invalid addPath direction '{direction}' for {afi}."),
                };
                if (mode == BgpAddPathMode.None)
                {
                    return;
                }
                if (afi == BgpAfi.Ipv6 && !seen.Contains("ipv6-unicast"))
                {
                    throw new InvalidDataException("IPv6 ADD-PATH requires ipv6-unicast.");
                }
                tuples.AddRange([0, (byte)afi, (byte)BgpSafi.Unicast, (byte)mode]);
            }
        }

        return (new(local, ListenPort), new(peer, PeerPort),
            new(LocalAs, HoldTimeSeconds, BinaryPrimitives.ReadUInt32BigEndian(id.GetAddressBytes()), capabilities));
    }

    /// <summary>
    /// Optional per-family ADD-PATH directions. Omitted families retain standard NLRI encoding.
    /// </summary>
    /// <param name="Ipv4">Classic or MP IPv4 unicast.</param>
    /// <param name="Ipv6">MP IPv6 unicast.</param>
    internal sealed record AddPathConfig(string Ipv4 = "none", string Ipv6 = "none");

    /// <summary>
    /// Encodes the MP unicast capability for a configured address family.
    /// </summary>
    /// <param name="afi">Address family to advertise.</param>
    /// <returns>The capability to include in OPEN.</returns>
    private static BgpCapability UnicastCapability(BgpAfi afi)
    {
        byte[] family = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(family, (ushort)afi);
        family[3] = (byte)BgpSafi.Unicast;
        return new((byte)BgpCapabilityCode.Multiprotocol, family);
    }

    /// <summary>
    /// Parses literal transport addresses without DNS or legacy abbreviated IPv4 syntax.
    /// </summary>
    /// <param name="text">Configured address.</param>
    /// <param name="field">Name used in diagnostics.</param>
    /// <returns>The parsed address.</returns>
    private static IPAddress ParseAddress(string text, string field)
    {
        if (!IPAddress.TryParse(text, out var address) ||
            (address.AddressFamily == AddressFamily.InterNetwork && address.ToString() != text))
        {
            throw new InvalidDataException($"Invalid {field}: '{text}'. Expected an IP literal.");
        }

        return address;
    }
}
