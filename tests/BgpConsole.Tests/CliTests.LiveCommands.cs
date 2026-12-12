using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BgpConsole.Tests;

public sealed partial class CliTests
{
    /// <summary>
    /// Checks live command acknowledgments against actual frames and verifies a replacement replays only the CSV.
    /// </summary>
    /// <param name="ipv6">Use MP IPv6 rather than classic IPv4.</param>
    /// <param name="identified">Negotiate path IDs for the tested family.</param>
    /// <param name="internalPeer">Match the local AS to exercise mandatory iBGP LOCAL_PREF.</param>
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    public async Task LiveCommandsAreStatelessAndSessionBound(bool ipv6, bool identified, bool internalPeer)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string config = Path.GetTempFileName();
        string routes = Path.GetTempFileName();
        string prefix = ipv6 ? "2001:db8:1::/48" : "198.51.100.0/24";
        string hop = ipv6 ? "2001:db8::1" : "192.0.2.1";
        string otherHop = ipv6 ? "2001:db8::2" : "192.0.2.2";
        var family = !identified ? BgpAddPathFamilies.None : ipv6 ? BgpAddPathFamilies.Ipv6 : BgpAddPathFamilies.Ipv4;
        try
        {
            await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new[] { new
            {
                name = "test", routes,
                localAddress = "127.0.0.1", peerAddress = "127.0.0.1", listenPort = 0,
                peerPort = ((IPEndPoint)listener.LocalEndpoint).Port, localAs = 64512, peerAs = internalPeer ? 64512 : 64513,
                routerId = "192.0.2.1", holdTimeSeconds = 0, capabilities = new[] { "ipv6-unicast" },
                addPath = new { ipv4 = "send", ipv6 = "send" }, endOfRib = new { ipv6DelaySeconds = 300 },
            } }), token);
            await File.WriteAllTextAsync(routes, identified
                ? $"prefix,next_hop,as_path,origin,path_id\n{prefix},{hop},64512,igp,100\n{prefix},{hop},64512,igp,200\n"
                : $"prefix,next_hop,as_path,origin\n{prefix},{hop},64512,igp\n", token);
            using var process = Start("--commands", "--config", config);
            try
            {
                await Request(new { op = "withdraw", prefix, pathId = 100 }, "none", "not_ready");
                string? previous = null;
                byte[] buffer = new byte[4096];
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    using var client = await listener.AcceptTcpClientAsync(token);
                    using var stream = client.GetStream();
                    await BgpMessageReader.ReadAsync(stream, buffer, token);
                    List<BgpCapability> caps = [new(1, Convert.FromHexString("00020001"))];
                    if (identified)
                    {
                        caps.Add(new(69, Convert.FromHexString(ipv6 ? "00020101" : "00010101")));
                    }
                    var peer = new BgpOpenMessage(internalPeer ? (ushort)64512 : (ushort)64513, 0, 2, caps);
                    int size = peer.Write(buffer.AsSpan(19));
                    await BgpMessageWriter.WriteAsync(stream, 1, buffer, size, token);
                    Assert.Equal(new BgpMessageHeader(19, 4), await BgpMessageReader.ReadAsync(stream, buffer, token));
                    await BgpMessageWriter.WriteAsync(stream, 4, buffer, 0, token);
                    var ready = await Response();
                    Assert.Equal("ready", ready.GetProperty("event").GetString());
                    string session = ready.GetProperty("session").GetString()!;
                    await ExpectUpdate(false, hop, identified ? [100u, 200u] : [null]);

                    if (previous is not null)
                    {
                        Assert.NotEqual(previous, session);
                        await Request(new { op = "withdraw", prefix, pathId = 100 }, previous, "stale_session");
                    }
                    previous = session;
                    await process.StandardInput.WriteLineAsync("{broken");
                    Assert.Equal("invalid_command", (await Response()).GetProperty("status").GetString());
                    uint? pathId = identified ? 100u : null;
                    if (identified)
                    {
                        await Request(new { op = "withdraw", prefix }, session, "path_id_required");
                    }
                    else
                    {
                        await Request(new { op = "withdraw", prefix, pathId = 100 }, session, "path_id_not_negotiated");
                        await Request(new { op = "announce", prefix, nextHop = "2001:db8::1", asPath = new[] { 64512 }, origin = "igp" },
                            session, "family_not_negotiated");
                    }
                    await Request(new { op = "withdraw", prefix = "invalid", pathId }, session, "invalid_prefix");
                    for (int repeat = 0; repeat < 2; repeat++)
                    {
                        await Request(new { op = "announce", prefix, nextHop = otherHop, asPath = new[] { 64512 }, origin = "igp", pathId,
                            localPref = 200, communities = new[] { "64512:42", "65535:65281" } }, session, "written");
                        await ExpectUpdate(false, otherHop, pathId);
                    }
                    await Request(new { op = "withdraw", prefix, pathId }, session, "written");
                    await ExpectUpdate(true, "", pathId);
                    client.Client.Shutdown(SocketShutdown.Send);
                    Assert.Null(await BgpMessageReader.ReadAsync(stream, buffer, token));

                    async Task ExpectUpdate(bool withdraw, string expectedHop, params uint?[] ids)
                    {
                        var header = await BgpMessageReader.ReadAsync(stream, buffer, token) ?? throw new EndOfStreamException();
                        Assert.Equal(2, header.Type);
                        var update = BgpUpdateMessage.Read(buffer.AsMemory(19, header.Length - 19), family);
                        var preference = update.Attributes.Where(a => a.Type == BgpPathAttributeType.LocalPreference);
                        if (internalPeer && !withdraw)
                        {
                            var attr = Assert.Single(preference);
                            Assert.Equal(BgpPathAttributeFlags.Transitive, attr.Flags);
                            Assert.Equal(Convert.FromHexString(expectedHop == otherHop ? "000000C8" : "00000064"), attr.Value.ToArray());
                        }
                        else
                        {
                            Assert.Empty(preference);
                        }
                        var communities = update.Attributes.Where(a => a.Type == BgpPathAttributeType.Communities);
                        if (expectedHop == otherHop && !withdraw)
                        {
                            var attr = Assert.Single(communities);
                            Assert.Equal(BgpPathAttributeFlags.Optional | BgpPathAttributeFlags.Transitive, attr.Flags);
                            Assert.Equal(Convert.FromHexString("FC00002AFFFFFF01"), attr.Value.ToArray());
                        }
                        else
                        {
                            Assert.Empty(communities);
                        }
                        if (ipv6)
                        {
                            var attr = update.Attributes[0];
                            Assert.Equal(withdraw ? BgpPathAttributeType.MpUnreach : BgpPathAttributeType.MpReach, attr.Type);
                            var paths = BgpIpv6Unicast.DecodePaths(attr);
                            Assert.Equal(ids, paths.PathIds!.Select(id => (uint?)id));
                            foreach (var network in paths.Prefixes)
                            {
                                Assert.Equal(prefix, network.ToString());
                            }
                            if (!withdraw)
                            {
                                Assert.Equal(expectedHop, Assert.Single(paths.NextHops).ToString());
                            }
                        }
                        else
                        {
                            var paths = withdraw ? update.Withdrawn : update.Announced;
                            Assert.Equal(ids.Length, paths.Count);
                            for (int i = 0; i < paths.Count; i++)
                            {
                                Assert.Equal(new BgpIpv4Prefix(0xc6336400, 24) with { PathId = ids[i] }, paths[i]);
                            }
                            if (!withdraw)
                            {
                                Assert.Equal(expectedHop, update.Attributes.Single(a => a.Type == BgpPathAttributeType.NextHop).ReadNextHop().ToString());
                            }
                        }
                    }
                }

                async Task Request(object fields, string session, string status)
                {
                    var request = JsonSerializer.SerializeToNode(fields)!.AsObject();
                    string id = Guid.NewGuid().ToString("N");
                    request["id"] = id;
                    request["session"] = session;
                    await process.StandardInput.WriteLineAsync(request.ToJsonString());
                    var response = await Response();
                    Assert.Equal(id, response.GetProperty("id").GetString());
                    Assert.Equal(status, response.GetProperty("status").GetString());
                }

                async Task<JsonElement> Response()
                {
                    var line = await process.StandardOutput.ReadLineAsync(token) ?? throw new EndOfStreamException();
                    return JsonSerializer.Deserialize<JsonElement>(line);
                }
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }
        }
        finally
        {
            File.Delete(routes);
            File.Delete(config);
        }
    }
}
