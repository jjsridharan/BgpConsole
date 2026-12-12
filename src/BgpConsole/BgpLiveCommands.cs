using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace BgpConsole;

/// <summary>
/// JSON Lines control interface. Only the current session is tracked, never the routes it has sent.
/// </summary>
/// <param name="output">Machine-readable event and response stream.</param>
internal sealed class BgpLiveCommands(TextWriter output)
{
    /// <summary>
    /// Strict JSON names and types prevent a misspelled field from changing an advertisement.
    /// </summary>
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    /// <summary>
    /// Published only after replay; a reconnect gets a fresh ID and mailbox.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Session> sessions = new();

    /// <summary>
    /// Reads commands in order, waiting for one definitive result before taking the next.
    /// </summary>
    /// <param name="input">Agent or terminal input.</param>
    /// <param name="token">Host shutdown.</param>
    internal async Task ReadAsync(TextReader input, CancellationToken token)
    {
        const int maxLine = 65536;
        var line = new StringBuilder();
        char[] chunk = new char[4096];
        bool oversized = false;
        while (true)
        {
            int count = await input.ReadAsync(chunk.AsMemory(), token);
            for (int i = 0; i < count; i++)
            {
                if (chunk[i] == '\n')
                {
                    await FinishLineAsync();
                }
                else if (line.Length < maxLine)
                {
                    line.Append(chunk[i]);
                }
                else
                {
                    oversized = true;
                }
            }
            if (count == 0)
            {
                if (line.Length != 0 || oversized)
                {
                    await FinishLineAsync();
                }
                return;
            }
        }

        async Task FinishLineAsync()
        {
            if (oversized)
            {
                Emit(new { id = (string?)null, status = "line_too_long" });
            }
            else
            {
                await ExecuteAsync(line.ToString(), token);
            }
            line.Clear();
            oversized = false;
        }
    }

    /// <summary>
    /// Dispatches a command only to the exact ready session named by the caller.
    /// </summary>
    /// <param name="line">One JSON command.</param>
    /// <param name="token">Host shutdown.</param>
    private async Task ExecuteAsync(string line, CancellationToken token)
    {
        Command? command;
        try
        {
            command = JsonSerializer.Deserialize<Command>(line, Json);
        }
        catch (JsonException ex)
        {
            string? id = null;
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.String)
                {
                    id = value.GetString();
                }
            }
            catch (JsonException)
            {
                // Invalid JSON has no reliable correlation ID.
            }
            Emit(new { id, status = "invalid_command", message = ex.Message });
            return;
        }

        if (command is null || string.IsNullOrWhiteSpace(command.Id) || string.IsNullOrWhiteSpace(command.Session))
        {
            Emit(new { id = command?.Id, status = "invalid_command", message = "Expected nonempty id and session." });
            return;
        }

        string status;
        if (!sessions.TryGetValue(command.Session, out var session))
        {
            status = sessions.IsEmpty ? "not_ready" : "stale_session";
        }
        else
        {
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            status = session.Mailbox.Writer.TryWrite((command, result)) ? await result.Task.WaitAsync(token) : "stale_session";
        }
        Emit(new { command.Id, command.Session, status });
    }

    /// <summary>
    /// Serves one session after replay. Unsent commands never migrate to a new connection.
    /// </summary>
    /// <param name="mp">Negotiated multiprotocol permissions.</param>
    /// <param name="families">Negotiated outbound ADD-PATH families.</param>
    /// <param name="write">The session's ordered writer.</param>
    /// <param name="token">This session's lifetime.</param>
    internal async Task ServeSessionAsync(string? peerName, BgpMpCapabilities mp, BgpAddPathFamilies families, bool internalPeer,
        Func<Memory<byte>, int, ValueTask> write, CancellationToken token)
    {
        var session = new Session(Guid.NewGuid().ToString("N"),
            Channel.CreateBounded<(Command, TaskCompletionSource<string>)>(1));
        byte[] buffer = new byte[BgpMessageHeader.MaxLength];
        sessions[session.Id] = session;
        try
        {
            Emit(new { @event = "ready", peer = peerName, session = session.Id });
            await foreach (var (command, result) in session.Mailbox.Reader.ReadAllAsync(token))
            {
                if (token.IsCancellationRequested)
                {
                    result.TrySetResult("stale_session");
                    break;
                }
                var (update, error) = command.ToUpdate(families, internalPeer);
                if (update is null || !mp.Allows(update, sending: true))
                {
                    result.TrySetResult(error ?? "family_not_negotiated");
                    continue;
                }
                int length;
                try
                {
                    length = update.Write(buffer.AsSpan(BgpMessageHeader.Size), families);
                }
                catch (ArgumentException)
                {
                    result.TrySetResult("update_too_large");
                    continue;
                }
                try
                {
                    await write(buffer, length);
                    result.TrySetResult("written");
                }
                finally
                {
                    result.TrySetResult("delivery_unknown");
                }
            }
        }
        finally
        {
            sessions.TryRemove(session.Id, out _);
            session.Mailbox.Writer.TryComplete();
            while (session.Mailbox.Reader.TryRead(out var pending))
            {
                pending.Result.TrySetResult("stale_session");
            }
        }
    }

    /// <summary>
    /// Emits one complete line, including on redirected stdout.
    /// </summary>
    /// <param name="value">Protocol event or result.</param>
    private void Emit(object value)
    {
        output.WriteLine(JsonSerializer.Serialize(value, Json));
        output.Flush();
    }

    /// <summary>
    /// Session-bound mailbox. Input dispatch allows just one outstanding command.
    /// </summary>
    /// <param name="Id">Opaque ID published on readiness.</param>
    /// <param name="Mailbox">Queue consumed only by this session.</param>
    private sealed record Session(string Id, Channel<(Command Command, TaskCompletionSource<string> Result)> Mailbox);

    /// <summary>
    /// A complete announcement or an explicit withdrawal; no fields are inherited from earlier commands.
    /// </summary>
    /// <param name="Id">Agent's correlation ID.</param>
    /// <param name="Session">Required target session.</param>
    /// <param name="Op">announce or withdraw.</param>
    /// <param name="Prefix">Canonical network in CIDR notation.</param>
    /// <param name="NextHop">Full announcement next hop.</param>
    /// <param name="AsPath">Ordered two-octet AS sequence.</param>
    /// <param name="Origin">igp, egp or incomplete.</param>
    /// <param name="PathId">Required only for negotiated ADD-PATH send.</param>
    private sealed record Command(string Id, string Session, string Op, string Prefix, string? NextHop = null,
        ushort[]? AsPath = null, string? Origin = null, uint? PathId = null, uint? LocalPref = null, string[]? Communities = null)
    {
        /// <summary>
        /// Builds one stateless UPDATE, validating the route and path-ID contract before writing.
        /// </summary>
        /// <param name="families">Active outbound path-ID families.</param>
        /// <returns>The update or a stable validation error code.</returns>
        internal (BgpUpdateMessage? Update, string? Error) ToUpdate(BgpAddPathFamilies families, bool internalPeer)
        {
            int slash = Prefix.IndexOf('/');
            if (slash < 0 || Prefix.Contains('%') || !IPNetwork.TryParse(Prefix, out var network) ||
                !IPAddress.TryParse(Prefix.AsSpan(0, slash), out var address) || !address.Equals(network.BaseAddress) ||
                (address.AddressFamily == AddressFamily.InterNetwork && !Prefix.AsSpan(0, slash).SequenceEqual(address.ToString())))
            {
                return (null, "invalid_prefix");
            }
            bool v4 = address.AddressFamily == AddressFamily.InterNetwork;
            bool identified = (families & (v4 ? BgpAddPathFamilies.Ipv4 : BgpAddPathFamilies.Ipv6)) != 0;
            if (identified != PathId.HasValue)
            {
                return (null, identified ? "path_id_required" : "path_id_not_negotiated");
            }
            var prefix = v4 ? new BgpIpv4Prefix(BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes()), (byte)network.PrefixLength)
                { PathId = PathId } : default;
            uint[]? ids = PathId is uint id ? [id] : null;
            if (Op == "withdraw")
            {
                if (NextHop is not null || AsPath is not null || Origin is not null || LocalPref.HasValue || Communities is not null)
                {
                    return (null, "unexpected_attributes");
                }
                return (v4 ? new([prefix], [], []) : new([], [BgpIpv6Unicast.Encode([network], pathIds: ids)], []), null);
            }
            if (Op != "announce")
            {
                return (null, "unknown_operation");
            }
            if (NextHop is null || NextHop.Contains('%') || !IPAddress.TryParse(NextHop, out var hop) ||
                (hop.AddressFamily == AddressFamily.InterNetwork && (!v4 || hop.ToString() != NextHop)))
            {
                return (null, "invalid_next_hop");
            }
            if (AsPath is null || AsPath.Contains((ushort)0))
            {
                return (null, "invalid_as_path");
            }
            if (AsPath.Length > BgpMessageHeader.MaxLength / sizeof(ushort))
            {
                return (null, "update_too_large");
            }
            BgpOrigin? origin = Origin switch
            {
                "igp" => BgpOrigin.Igp,
                "egp" => BgpOrigin.Egp,
                "incomplete" => BgpOrigin.Incomplete,
                _ => null,
            };
            if (origin is null)
            {
                return (null, "invalid_origin");
            }
            bool classic = hop.AddressFamily == AddressFamily.InterNetwork;
            uint[] values = Communities is { Length: > 0 } ? new uint[Communities.Length] : [];
            for (int i = 0; i < values.Length; i++)
            {
                if (!BgpRoutePolicyAttributes.TryCommunity(Communities![i], out values[i]))
                {
                    return (null, "invalid_community");
                }
            }
            var route = new BgpRoute(prefix, classic ? BinaryPrimitives.ReadUInt32BigEndian(hop.GetAddressBytes()) : 0, AsPath, origin.Value)
                { LocalPref = LocalPref, Communities = values };
            var attrs = BgpRouteFileSource.EncodeAttributes(route, classic, internalPeer);
            if (classic)
            {
                return (new([], attrs, [prefix]), null);
            }
            var reach = v4 ? BgpIpv6Unicast.EncodeIpv4([network], hop, ids) : BgpIpv6Unicast.Encode([network], hop, ids);
            return (new([], [reach, .. attrs], []), null);
        }
    }
}
