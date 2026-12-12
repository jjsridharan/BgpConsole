using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BgpConsole.Tests;

public sealed partial class CliTests
{
    /// <summary>
    /// Three peers share one listener and two files. After deleting the files, only B reconnects
    /// and replays; A and C still accept commands on their original sessions.
    /// </summary>
    [Fact]
    public async Task SharesRouteSnapshotsButNotPeerSessions()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var dir = Directory.CreateTempSubdirectory("bgp-multi-");
        string config = Path.Combine(dir.FullName, "peers.json");
        string Routes(string name)
        {
            return Path.Combine(dir.FullName, name);
        }
        const string header = "prefix,next_hop,as_path,origin\n";
        const string common = "00000012400101004002040201FC00400304C000020118C6336418CB0071";
        const string distinct = "00000012400101004002040201FC00400304C000020118C00002";
        var clients = new List<TcpClient>();
        try
        {
            await File.WriteAllTextAsync(Routes("common.csv"), header + "198.51.100.0/24,192.0.2.1,64512,igp\n203.0.113.0/24,192.0.2.1,64512,igp", token);
            await File.WriteAllTextAsync(Routes("other.csv"), header + "192.0.2.0/24,192.0.2.1,64512,igp", token);
            var peers = Enumerable.Range(1, 3).Select(i =>
            {
                return new { name = $"peer-{i}", routes = i == 1 ? "./common.csv" : i == 2 ? "common.csv" : "other.csv",
                    localAddress = "127.0.0.1", peerAddress = $"127.0.0.{i + 1}", localAs = 64512, peerAs = 64513,
                    listenPort = 0, routerId = $"192.0.2.{i}", holdTimeSeconds = 0, passive = true };
            });
            await File.WriteAllTextAsync(config, JsonSerializer.Serialize(peers), token);
            using var proc = Start("--commands", "--config", config);
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    Assert.StartsWith("Loaded ", await proc.StandardError.ReadLineAsync(token));
                }
                var line = await proc.StandardError.ReadLineAsync(token) ?? throw new EndOfStreamException();
                Assert.StartsWith("Listening on ", line);
                var endpoint = IPEndPoint.Parse(line["Listening on ".Length..line.IndexOf(';')]);
                File.Delete(Routes("common.csv"));
                File.Delete(Routes("other.csv"));
                byte[] buffer = new byte[4096];
                var a = await Connect(1);
                var b = await Connect(2);
                var c = await Connect(3);
                var oldStream = b.client.GetStream();
                b.client.Client.Shutdown(SocketShutdown.Send);
                Assert.Null(await BgpMessageReader.ReadAsync(oldStream, buffer, token));
                var replacement = await Connect(2);
                Assert.NotEqual(b.session, replacement.session);
                await Withdraw(b.session, "stale_session");
                foreach (var active in new[] { a, replacement, c })
                {
                    await Withdraw(active.session, "written");
                    Assert.Equal(new BgpMessageHeader(27, 2), await BgpMessageReader.ReadAsync(active.client.GetStream(), buffer, token));
                    Assert.Equal(Convert.FromHexString("000418CB00710000"), buffer[19..27]);
                }

                async Task<(TcpClient client, string session)> Connect(int i)
                {
                    var client = new TcpClient(new IPEndPoint(IPAddress.Parse($"127.0.0.{i + 1}"), 0));
                    clients.Add(client);
                    await client.ConnectAsync(endpoint, token);
                    var stream = client.GetStream();
                    var open = await BgpMessageReader.ReadAsync(stream, buffer, token);
                    Assert.Equal(new BgpMessageHeader(29, 1), open);
                    Assert.Equal(0xc0000200u + (uint)i, BgpOpenMessage.Read(buffer.AsSpan(19, 10)).Identifier);
                    int size = new BgpOpenMessage(64513, 0, 100, []).Write(buffer.AsSpan(19));
                    await BgpMessageWriter.WriteAsync(stream, 1, buffer, size, token);
                    Assert.Equal(new BgpMessageHeader(19, 4), await BgpMessageReader.ReadAsync(stream, buffer, token));
                    await BgpMessageWriter.WriteAsync(stream, 4, buffer, 0, token);
                    byte[] expected = Convert.FromHexString(i < 3 ? common : distinct);
                    Assert.Equal(new BgpMessageHeader((ushort)(19 + expected.Length), 2), await BgpMessageReader.ReadAsync(stream, buffer, token));
                    Assert.Equal(expected, buffer[19..(19 + expected.Length)]);
                    var ready = await Response();
                    Assert.Equal($"peer-{i}", ready.GetProperty("peer").GetString());
                    return (client, ready.GetProperty("session").GetString()!);
                }

                async Task Withdraw(string session, string status)
                {
                    await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { session, id = "w", op = "withdraw", prefix = "203.0.113.0/24" }));
                    Assert.Equal(status, (await Response()).GetProperty("status").GetString());
                }

                async Task<JsonElement> Response()
                {
                    return JsonSerializer.Deserialize<JsonElement>(await proc.StandardOutput.ReadLineAsync(token) ?? throw new EndOfStreamException());
                }
            }
            finally
            {
                if (!proc.HasExited)
                {
                    proc.Kill();
                    await proc.WaitForExitAsync();
                }
            }
        }
        finally
        {
            foreach (var client in clients)
            {
                client.Dispose();
            }
            dir.Delete(recursive: true);
        }
    }
}
