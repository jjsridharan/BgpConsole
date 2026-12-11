using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;

namespace BgpConsole.Tests;

/// <summary>
/// Checks EOR ordering and per-session deadlines over TCP with a virtual clock.
/// </summary>
public sealed class BgpEndOfRibTests
{
    /// <summary>
    /// Delays or withholds the second family while proving route writes precede the first marker.
    /// </summary>
    /// <param name="ipv6First">Whether the first marker should be IPv6.</param>
    /// <param name="withhold">Withhold the second family instead of delaying it.</param>
    /// <param name="offerIpv6">Whether the remote peer negotiates IPv6.</param>
    /// <param name="addPath">Whether ADD-PATH is enabled in both directions.</param>
    [Theory]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, false, false)]
    public async Task SendsOnlyScheduledMarkersAfterReplay(bool ipv6First, bool withhold, bool offerIpv6, bool addPath)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var listener = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        var clock = new FakeTimeProvider();
        int? secondDelay = withhold ? null : 5;
        var routes = Channel.CreateUnbounded<BgpUpdateMessage>();
        var observed = Channel.CreateUnbounded<BgpAfi>();
        var manager = new BgpPeerSessionManager
        {
            Passive = true,
            EndOfRib = new(ipv6First ? secondDelay : 0, ipv6First ? 0 : secondDelay),
            OutboundUpdates = routes.Reader.ReadAllAsync,
        };
        manager.EndOfRibReceived += family =>
        {
            observed.Writer.TryWrite(family);
        };
        List<BgpCapability> caps = [new(1, Convert.FromHexString("00020001"))];
        if (addPath)
        {
            caps.Add(new(69, Convert.FromHexString("0001010300020103")));
        }
        var run = manager.RunAsync(listener, new IPEndPoint(IPAddress.Loopback, 179), new BgpOpenMessage(64512, 0, 1, caps),
            64513, stop.Token, clock);
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(listener.LocalEndPoint, token);
            using var stream = client.GetStream();
            byte[] buffer = new byte[4096];
            await BgpMessageReader.ReadAsync(stream, buffer, token);
            int size = new BgpOpenMessage(64513, 0, 2, offerIpv6 ? caps : []).Write(buffer.AsSpan(19));
            await BgpMessageWriter.WriteAsync(stream, 1, buffer, size, token);
            Assert.Equal(new BgpMessageHeader(19, 4), await BgpMessageReader.ReadAsync(stream, buffer, token));
            await BgpMessageWriter.WriteAsync(stream, 4, buffer, 0, token);

            var route = Convert.FromHexString("00000012400101004002040201FC00400304C000020118CB0071");
            routes.Writer.TryWrite(BgpUpdateMessage.Read(route));
            var expectedRoute = addPath ? Convert.FromHexString("00000012400101004002040201FC00400304C00002010000000018CB0071") : route;
            Assert.Equal(expectedRoute, await ReadUpdate());
            routes.Writer.Complete();
            byte[] v4 = Convert.FromHexString("00000000");
            byte[] v6 = Convert.FromHexString("00000006800F03000201");
            Assert.Equal(ipv6First ? v6 : v4, await ReadUpdate());

            // Echo the first marker and use recognition on the receive loop as a synchronization point.
            byte[] first = ipv6First ? v6 : v4;
            first.CopyTo(buffer, 19);
            await BgpMessageWriter.WriteAsync(stream, 2, buffer, first.Length, token);
            Assert.Equal(ipv6First ? BgpAfi.Ipv6 : BgpAfi.Ipv4, await observed.Reader.ReadAsync(token));

            clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
            var pending = ReadUpdate();
            Assert.False(pending.IsCompleted);
            clock.Advance(TimeSpan.FromTicks(1));
            if (!withhold && offerIpv6)
            {
                Assert.Equal(ipv6First ? v4 : v6, await pending);
                pending = ReadUpdate();
            }
            clock.Advance(TimeSpan.FromMinutes(5));
            client.Client.Shutdown(SocketShutdown.Send);
            Assert.Null(await pending);

            async Task<byte[]?> ReadUpdate()
            {
                var header = await BgpMessageReader.ReadAsync(stream, buffer, token);
                if (header is null)
                {
                    return null;
                }
                Assert.Equal(2, header.Value.Type);
                return buffer[19..header.Value.Length];
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            {
                return run.WaitAsync(token);
            });
        }
    }
}
