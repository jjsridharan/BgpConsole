using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace BgpConsole;

/// <summary>
/// Console host for one configured peer and a replayable route CSV.
/// </summary>
internal static class Program
{
    /// <summary>
    /// Command syntax printed for help and usage errors.
    /// </summary>
    private const string Usage = "Usage: BgpConsole --config <peer.json> --routes <routes.csv>";

    /// <summary>
    /// Runs until Ctrl+C, a startup error, or a fatal input failure.
    /// </summary>
    /// <param name="args">CLI switches and paths, resolved from the current directory.</param>
    /// <returns>Zero for help or graceful shutdown, two for usage errors, one for other failures.</returns>
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        if (args is not [var first, var firstPath, var second, var secondPath] ||
            (first, second) is not ("--config", "--routes") and not ("--routes", "--config") ||
            string.IsNullOrWhiteSpace(firstPath) || string.IsNullOrWhiteSpace(secondPath) ||
            firstPath.StartsWith("--", StringComparison.Ordinal) || secondPath.StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        string configPath = first == "--config" ? firstPath : secondPath;
        string routePath = first == "--routes" ? firstPath : secondPath;
        using var stop = new CancellationTokenSource();
        using var trace = new TextWriterTraceListener(Console.Error);
        Trace.Listeners.Add(trace);
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        Exception? inputError = null;
        try
        {
            var config = await PeerConfig.LoadAsync(configPath, stop.Token);
            var (local, peer, open) = config.Resolve();
            // Check access now, without parsing a potentially large route file twice.
            File.OpenRead(routePath).Dispose();
            var source = new BgpRouteFileSource(routePath);
            var manager = new BgpPeerSessionManager { Passive = config.Passive, OutboundUpdates = ReadRoutesAsync };
            manager.Established += (remote, outbound) =>
            {
                Console.Error.WriteLine($"Established {peer.Address} AS {remote.MyAs} ({(outbound ? "outbound" : "inbound")}).");
            };
            using var listener = new BgpTcpListener(local);
            Console.Error.WriteLine($"Listening on {listener.LocalEndPoint}; peer {peer}; passive={config.Passive}.");
            await manager.RunAsync(listener, peer, open, config.PeerAs, stop.Token);

            async IAsyncEnumerable<BgpUpdateMessage> ReadRoutesAsync([EnumeratorCancellation] CancellationToken token)
            {
                await using var rows = source.ReadUpdatesAsync(token).GetAsyncEnumerator();
                while (true)
                {
                    try
                    {
                        if (!await rows.MoveNextAsync())
                        {
                            yield break;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        // A broken input is not a transient peer failure: do not reopen it on every retry.
                        inputError = ex;
                        await stop.CancelAsync();
                        throw;
                    }

                    yield return rows.Current;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Input failure and operator shutdown both drain the manager; distinguish them below.
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or SocketException or ArgumentException)
        {
            Console.Error.WriteLine($"BgpConsole: {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            Trace.Listeners.Remove(trace);
        }

        if (inputError is not null)
        {
            Console.Error.WriteLine($"Incomplete load from '{routePath}': {inputError.Message}");
            return 1;
        }

        return 0;
    }
}
