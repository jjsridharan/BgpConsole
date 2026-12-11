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
internal sealed record PeerConfig(string LocalAddress, string PeerAddress, ushort LocalAs, ushort PeerAs,
    string RouterId, int ListenPort = 179, int PeerPort = 179, ushort HoldTimeSeconds = 90,
    bool Passive = false, string[]? Capabilities = null)
{
    /// <summary>
    /// Reads a case-sensitive camelCase config, rejecting typos and omitted required fields.
    /// </summary>
    /// <param name="path">Source JSON file.</param>
    /// <param name="token">Cancels config I/O.</param>
    /// <returns>The configuration, before protocol validation.</returns>
    internal static async Task<PeerConfig> LoadAsync(string path, CancellationToken token)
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
        return await JsonSerializer.DeserializeAsync<PeerConfig>(file, options, token)
            ?? throw new InvalidDataException("Expected a JSON peer configuration object.");
    }

    /// <summary>
    /// Validates endpoints and OPEN settings before opening any sockets.
    /// </summary>
    /// <returns>Local listener endpoint, remote peer endpoint, and the local OPEN message.</returns>
    internal (IPEndPoint Local, IPEndPoint Peer, BgpOpenMessage Open) Resolve()
    {
        var local = ParseAddress(LocalAddress, "localAddress");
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
            if (name is not ("ipv4-unicast" or "ipv6-unicast" or "extended-next-hop") || !seen.Add(name))
            {
                throw new InvalidDataException($"Unsupported or duplicate capability '{name}'. Supported: ipv4-unicast, ipv6-unicast, extended-next-hop.");
            }

            capabilities.Add(name == "extended-next-hop" ? new(5, new byte[] { 0, 1, 0, 1, 0, 2 })
                : new(1, new byte[] { 0, name == "ipv4-unicast" ? (byte)1 : (byte)2, 0, 1 }));
        }
        if (seen.Contains("extended-next-hop") && !seen.Contains("ipv4-unicast"))
        {
            throw new InvalidDataException("extended-next-hop requires ipv4-unicast (MP IPv4 NLRI).");
        }

        return (new(local, ListenPort), new(peer, PeerPort),
            new(LocalAs, HoldTimeSeconds, BinaryPrimitives.ReadUInt32BigEndian(id.GetAddressBytes()), capabilities));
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
