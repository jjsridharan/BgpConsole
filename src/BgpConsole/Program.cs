using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;

namespace BgpConsole;

/// <summary>
/// Runs the peers in one JSON array with independent sessions and shared route-file snapshots.
/// </summary>
internal static class Program
{
    /// <summary>
    /// Command syntax printed for help and usage errors.
    /// </summary>
    private const string Usage = "Usage: BgpConsole --config <peers.json> [--commands] [--output <single-peer.csv>]";

    /// <summary>
    /// Runs until Ctrl+C, a startup error or fatal file I/O failure.
    /// </summary>
    /// <param name="args">CLI switches.</param>
    /// <returns>Zero for normal shutdown/help, two for usage errors, one for other failures.</returns>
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
            if (args[i] is not ("--config" or "--output") || i + 1 >= args.Length ||
                string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !paths.TryAdd(args[i], args[i + 1]))
            {
                Console.Error.WriteLine(Usage);
                return 2;
            }
            i++;
        }
        if (!paths.TryGetValue("--config", out string? path))
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        using var stop = new CancellationTokenSource();
        using var trace = new TextWriterTraceListener(Console.Error);
        Trace.Listeners.Add(trace);
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            await RunAsync(Path.GetFullPath(path), commands, paths.GetValueOrDefault("--output"), stop);
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return 0;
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
    }

    /// <summary>
    /// Validates identities and parses unique CSVs before starting listeners and peer supervisors.
    /// </summary>
    /// <param name="path">Absolute config path; relative inputs and outputs resolve beside it.</param>
    /// <param name="commands">Enable JSON Lines command dispatch.</param>
    /// <param name="outputOverride">Optional receive dump for a single peer, relative to the working directory.</param>
    /// <param name="stop">Host shutdown signal.</param>
    private static async Task RunAsync(string path, bool commands, string? outputOverride, CancellationTokenSource stop)
    {
        var peers = await PeerConfig.LoadAsync(path, stop.Token);
        if (outputOverride is not null)
        {
            if (peers.Length != 1 || peers[0].Output is not null)
            {
                throw new InvalidDataException("--output requires one peer with no output path already configured.");
            }
            peers[0] = peers[0] with { Output = Path.GetFullPath(outputOverride) };
        }
        string directory = Path.GetDirectoryName(path)!;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var datasets = new Dictionary<string, IReadOnlyList<(BgpRoute Route, (IPNetwork Prefix, IPAddress NextHop)? Mp)>>(comparer);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var outputs = new HashSet<string>(comparer);
        var endpoints = new HashSet<(IPEndPoint, IPAddress)>();
        var entries = peers.Select(config =>
        {
            var (local, peer, open) = config.Resolve();
            if (string.IsNullOrWhiteSpace(config.Name) || !names.Add(config.Name) || string.IsNullOrWhiteSpace(config.Routes))
            {
                throw new InvalidDataException("Each peer requires a unique nonempty name and a routes path.");
            }
            if (!endpoints.Add((local, peer.Address)))
            {
                throw new InvalidDataException($"Ambiguous inbound peer {peer.Address} on {local}.");
            }
            var routes = Path.GetFullPath(config.Routes, directory);
            var output = config.Output is null ? null : Path.GetFullPath(config.Output, directory);
            if (output is not null && !outputs.Add(output))
            {
                throw new InvalidDataException($"Multiple peers use output file '{output}'.");
            }
            return (config, local, peer, open, routes, output);
        }).ToArray();
        foreach (var routes in entries.Select(p => p.routes).Distinct(comparer))
        {
            var rows = await BgpRouteCsvReader.ReadAnnouncementsAsync(routes, stop.Token).ToArrayAsync(stop.Token);
            datasets.Add(routes, Array.AsReadOnly(rows));
            Console.Error.WriteLine($"Loaded {rows.Length} routes from {routes}.");
        }

        var live = commands ? new BgpLiveCommands(Console.Out) : null;
        var workers = new List<Task>();
        var resources = new Stack<IDisposable>();
        var fatal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            foreach (var group in entries.GroupBy(p => p.local))
            {
                var listener = new BgpTcpListener(group.Key);
                resources.Push(listener);
                var inboxes = new Dictionary<IPAddress, Channel<Socket>>();
                foreach (var (config, _, peer, open, routes, output) in group)
                {
                    var source = new BgpRouteFileSource(routes, config.LocalAs == config.PeerAs) { Snapshot = datasets[routes] };
                    var manager = new BgpPeerSessionManager { Passive = config.Passive, SessionUpdates = source.ReadUpdatesAsync, EndOfRib = config.EndOfRib,
                        LiveCommands = live, PeerName = config.Name };
                    manager.Established += (remote, outbound) =>
                    {
                        Console.Error.WriteLine($"[{config.Name}] Established {peer.Address} AS {remote.MyAs} ({(outbound ? "outbound" : "inbound")}).");
                    };
                    manager.EndOfRibReceived += family =>
                    {
                        Console.Error.WriteLine($"[{config.Name}] Received {family} unicast End-of-RIB from {peer.Address}.");
                    };
                    if (output is not null)
                    {
                        var dump = new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
                        resources.Push(dump);
                        bool includeId = BgpAddPath.Offers(open).Receive != BgpAddPathFamilies.None;
                        dump.WriteLine(BgpReceivedRouteCsv.Header + (includeId ? ",path_id" : "") + ",local_pref,communities");
                        dump.Flush();
                        manager.DecodedUpdateReceived += update =>
                        {
                            try
                            {
                                BgpReceivedRouteCsv.Write(dump, peer.Address, update, includeId);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                fatal.TrySetException(new IOException($"Incomplete dump to '{output}'.", ex));
                                throw;
                            }
                        };
                    }
                    var inbox = Channel.CreateBounded<Socket>(1);
                    inboxes.Add(peer.Address, inbox);
                    Console.Error.WriteLine($"Listening on {listener.LocalEndPoint}; peer {config.Name} {peer}; passive={config.Passive}.");
                    workers.Add(manager.RunPeerAsync(listener.LocalEndPoint, inbox.Reader.ReadAsync, peer, open, config.PeerAs, stop.Token));

                }
                workers.Add(DispatchAsync(listener, inboxes, stop.Token));
            }
            if (live is not null)
            {
                // EOF stops command input, not peer sessions. A terminal read may block on Windows.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var stdin = new StreamReader(Console.OpenStandardInput());
                        await live.ReadAsync(stdin, stop.Token);
                    }
                    catch (IOException ex)
                    {
                        fatal.TrySetException(ex);
                    }
                });
            }
            var finished = await Task.WhenAny(workers.Append(fatal.Task));
            await finished;
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await Task.WhenAll(workers);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // Expected on host shutdown or after a startup failure.
            }
            finally
            {
                while (resources.TryPop(out var resource))
                {
                    resource.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Hands each accepted connection to the configured remote IP for this local listener.
    /// </summary>
    /// <param name="listener">Shared bound endpoint.</param>
    /// <param name="inboxes">Bounded per-peer inbound queues.</param>
    /// <param name="token">Host shutdown.</param>
    private static async Task DispatchAsync(BgpTcpListener listener, Dictionary<IPAddress, Channel<Socket>> inboxes, CancellationToken token)
    {
        try
        {
            while (true)
            {
                var socket = await listener.AcceptAsync(token);
                var address = ((IPEndPoint)socket.RemoteEndPoint!).Address;
                if (!inboxes.TryGetValue(address, out var inbox) || !inbox.Writer.TryWrite(socket))
                {
                    socket.Dispose();
                }
            }
        }
        finally
        {
            foreach (var inbox in inboxes.Values)
            {
                while (inbox.Reader.TryRead(out var socket))
                {
                    socket.Dispose();
                }
            }
        }
    }
}
