using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BgpConsole.Tests;

/// <summary>
/// Runs the actual CLI with a temporary config and an independently scripted loopback peer.
/// </summary>
public sealed class CliTests
{
    /// <summary>
    /// Checks OPEN configuration and CSV delivery, then forces a file error on replay and verifies the exit status.
    /// </summary>
    [Fact]
    public async Task ConfiguredProcessAdvertisesRoutesAndFailsOnBrokenReplay()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        using var peer = new TcpListener(IPAddress.Loopback, 0);
        peer.Start();
        string config = Path.GetTempFileName();
        string routes = Path.GetTempFileName();
        string output = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.csv");
        try
        {
            await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new
            {
                localAddress = "127.0.0.1", peerAddress = "127.0.0.1", listenPort = 0,
                peerPort = ((IPEndPoint)peer.LocalEndpoint).Port, localAs = 64512, peerAs = 64513,
                routerId = "192.0.2.1", holdTimeSeconds = 0, capabilities = new[] { "ipv4-unicast" },
            }), token);
            const string header = "prefix,next_hop,as_path,origin\n";
            await File.WriteAllTextAsync(routes, header + "203.0.113.0/24,192.0.2.1,64512,igp", token);
            using var process = Start("--output", output, "--routes", routes, "--config", config);
            try
            {
                var diagnostics = process.StandardError.ReadToEndAsync(token);
                byte[] buffer = new byte[4096];
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    using var client = await peer.AcceptTcpClientAsync(token);
                    using var stream = client.GetStream();
                    var open = await BgpMessageReader.ReadAsync(stream, buffer, token);
                    Assert.Equal(new BgpMessageHeader(37, 1), open);
                    Assert.Equal(Convert.FromHexString("04FC000000C0000201080206010400010001"), buffer[19..37]);
                    int size = new BgpOpenMessage(64513, 0, 2, []).Write(buffer.AsSpan(19));
                    await BgpMessageWriter.WriteAsync(stream, 1, buffer, size, token);
                    Assert.Equal(new BgpMessageHeader(19, 4), await BgpMessageReader.ReadAsync(stream, buffer, token));
                    await BgpMessageWriter.WriteAsync(stream, 4, buffer, 0, token);
                    if (attempt == 0)
                    {
                        Assert.Equal(new BgpMessageHeader(45, 2), await BgpMessageReader.ReadAsync(stream, buffer, token));
                        Assert.Equal(Convert.FromHexString("00000012400101004002040201FC00400304C000020118CB0071"), buffer[19..45]);
                        foreach (string hex in new[]
                        {
                            "00000012400101004002040201FC01400304C000020218C6336418CB0071",
                            "00000012400101004002040201FC01400304C000020318C63364",
                            "000418C633640000",
                        })
                        {
                            byte[] payload = Convert.FromHexString(hex);
                            payload.CopyTo(buffer, BgpMessageHeader.Size);
                            await BgpMessageWriter.WriteAsync(stream, 2, buffer, payload.Length, token);
                        }

                        await File.WriteAllTextAsync(routes, header + "bad,192.0.2.1,,igp", token);
                        client.Client.Shutdown(SocketShutdown.Send);
                        Assert.Null(await BgpMessageReader.ReadAsync(stream, buffer, token));
                        using var liveDump = new StreamReader(new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                        Assert.Equal(new[]
                        {
                            "peer,action,prefix,next_hop,as_path,origin,attributes_hex",
                            "127.0.0.1,announce,198.51.100.0/24,192.0.2.2,64513,igp,40:01:00 40:02:0201FC01 40:03:C0000202",
                            "127.0.0.1,announce,203.0.113.0/24,192.0.2.2,64513,igp,40:01:00 40:02:0201FC01 40:03:C0000202",
                            "127.0.0.1,announce,198.51.100.0/24,192.0.2.3,64513,igp,40:01:00 40:02:0201FC01 40:03:C0000203",
                            "127.0.0.1,withdraw,198.51.100.0/24,,,,",
                        }, (await liveDump.ReadToEndAsync(token)).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
                    }
                    else
                    {
                        await process.WaitForExitAsync(token);
                    }
                }

                Assert.Equal(1, process.ExitCode);
                Assert.Contains($"{routes}: row 2, column 1", await diagnostics);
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
            File.Delete(config);
            File.Delete(routes);
            File.Delete(output);
        }
    }

    /// <summary>
    /// Starts the compiled app with argument boundaries preserved.
    /// </summary>
    /// <param name="args">CLI switches and values.</param>
    /// <returns>The owned child process.</returns>
    private static Process Start(params string[] args)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardError = true };
        info.ArgumentList.Add(typeof(BgpHandshake).Assembly.Location);
        foreach (string arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        return Process.Start(info) ?? throw new InvalidOperationException("Could not start BgpConsole.");
    }
}
