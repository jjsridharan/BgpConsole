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
    private const string Usage = "Usage: BgpConsole --config <peer.json> --routes <routes.csv> [--output <received.csv>] [--commands]";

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

        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        bool commands = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--commands" && !commands)
            {
                commands = true;
                continue;
            }
            if (i + 1 >= args.Length || args[i] is not ("--config" or "--routes" or "--output") ||
                string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !paths.TryAdd(args[i], args[i + 1]))
            {
                Console.Error.WriteLine(Usage);
                return 2;
            }
            i++;
        }

        if (!paths.TryGetValue("--config", out string? configPath) ||
            !paths.TryGetValue("--routes", out string? routePath))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        paths.TryGetValue("--output", out string? outputPath);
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
        Exception? outputError = null;
        try
        {
            var config = await PeerConfig.LoadAsync(configPath, stop.Token);
            var (local, peer, open) = config.Resolve();
            // Check access now, without parsing a potentially large route file twice.
            File.OpenRead(routePath).Dispose();
            var source = new BgpRouteFileSource(routePath, config.LocalAs == config.PeerAs);
            var live = commands ? new BgpLiveCommands(Console.Out) : null;
            var manager = new BgpPeerSessionManager { Passive = config.Passive, SessionUpdates = ReadRoutesAsync, EndOfRib = config.EndOfRib, LiveCommands = live };
            manager.Established += (remote, outbound) =>
            {
                Console.Error.WriteLine($"Established {peer.Address} AS {remote.MyAs} ({(outbound ? "outbound" : "inbound")}).");
            };
            manager.EndOfRibReceived += family =>
            {
                Console.Error.WriteLine($"Received {family} unicast End-of-RIB from {peer.Address}.");
            };
            using var listener = new BgpTcpListener(local);
            using var dump = outputPath is null ? null : new StreamWriter(new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            if (dump is not null)
            {
                bool includePathId = BgpAddPath.Offers(open).Receive != BgpAddPathFamilies.None;
                dump.WriteLine(BgpReceivedRouteCsv.Header + (includePathId ? ",path_id" : "") + ",local_pref,communities");
                dump.Flush();
                manager.DecodedUpdateReceived += update =>
                {
                    try
                    {
                        BgpReceivedRouteCsv.Write(dump, peer.Address, update, includePathId);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        outputError = ex;
                        stop.Cancel();
                        throw;
                    }
                };
            }

            Console.Error.WriteLine($"Listening on {listener.LocalEndPoint}; peer {peer}; passive={config.Passive}.");
            var run = manager.RunAsync(listener, peer, open, config.PeerAs, stop.Token);
            if (live is not null)
            {
                // Interactive console reads can block a thread; never run one on the BGP supervisor.
                var input = Task.Run(async () =>
                {
                    using var stdin = new StreamReader(Console.OpenStandardInput());
                    await live.ReadAsync(stdin, stop.Token);
                });
                if (await Task.WhenAny(run, input) == input && input.IsFaulted)
                {
                    await stop.CancelAsync();
                    try
                    {
                        await run;
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        // Propagate the original input error below.
                    }
                    await input;
                }
            }
            await run;

            async IAsyncEnumerable<BgpUpdateMessage> ReadRoutesAsync(BgpAddPathFamilies families, [EnumeratorCancellation] CancellationToken token)
            {
                await using var rows = source.ReadUpdatesAsync(families, token).GetAsyncEnumerator();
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

        if (outputError is not null)
        {
            Console.Error.WriteLine($"Incomplete dump to '{outputPath}': {outputError.Message}");
            return 1;
        }

        if (inputError is not null)
        {
            Console.Error.WriteLine($"Incomplete load from '{routePath}': {inputError.Message}");
            return 1;
        }

        return 0;
    }
}
