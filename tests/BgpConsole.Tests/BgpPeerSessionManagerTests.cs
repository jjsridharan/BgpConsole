using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;

namespace BgpConsole.Tests;

/// <summary>
/// Exercises session ownership using two real TCP connections to a scripted BGP peer.
/// </summary>
public sealed class BgpPeerSessionManagerTests
{
    /// <summary>
    /// Verifies actual CSV-to-wire frames, including a complete replay on a replacement TCP session.
    /// </summary>
    [Fact]
    public async Task EstablishedSessionsAdvertiseCsvFromRowOne()
    {
        string path = Path.GetTempFileName();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var local = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        try
        {
            await File.WriteAllTextAsync(path, """
                prefix,next_hop,as_path,origin
                203.0.113.0/25,192.0.2.1,64512 64496,igp
                203.0.113.128/25,192.0.2.1,64512 64496,igp
                198.51.100.0/24,192.0.2.2,64513,igp
                """, token);
            var manager = new BgpPeerSessionManager { Passive = true, OutboundUpdates = new BgpRouteFileSource(path).ReadUpdatesAsync };
            var run = manager.RunAsync(local, new IPEndPoint(IPAddress.Loopback, 179), new BgpOpenMessage(64512, 0, 1, []), 64513, stop.Token);
            try
            {
                byte[] buffer = new byte[4096];
                for (int session = 0; session < 2; session++)
                {
                    using var client = new TcpClient(AddressFamily.InterNetwork);
                    await client.ConnectAsync(local.LocalEndPoint, token);
                    using var stream = client.GetStream();
                    await ExpectFrameAsync(stream, 1, buffer, token);
                    await SendOpenAsync(stream, buffer, 0, token);
                    await ExpectFrameAsync(stream, 4, buffer, token);
                    await BgpMessageWriter.WriteAsync(stream, 4, buffer, 0, token);

                    var first = await ExpectFrameAsync(stream, 2, buffer, token);
                    Assert.Equal(Convert.FromHexString("00000014400101004002060202FC00FBF0400304C000020119CB00710019CB007180"), buffer[19..first.Length]);
                    var second = await ExpectFrameAsync(stream, 2, buffer, token);
                    Assert.Equal(Convert.FromHexString("00000012400101004002040201FC01400304C000020218C63364"), buffer[19..second.Length]);
                    client.Client.Shutdown(SocketShutdown.Send);
                    Assert.Null(await BgpMessageReader.ReadAsync(stream, buffer, token));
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
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Advertises a prefix after confirmation, then receives the peer's withdrawal after the finite source ends.
    /// </summary>
    [Fact]
    public async Task EstablishedSessionExchangesIpv4Updates()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var local = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        var queue = Channel.CreateUnbounded<BgpUpdateMessage>();
        byte[] announcement = Convert.FromHexString("00000012400101004002040201FC00400304C000020118CB0071");
        queue.Writer.TryWrite(BgpUpdateMessage.Read(announcement));
        queue.Writer.Complete();
        var manager = new BgpPeerSessionManager
        {
            Passive = true,
            OutboundUpdates = queue.Reader.ReadAllAsync,
        };
        var withdrawn = new TaskCompletionSource<BgpIpv4Prefix>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Ipv4UpdateReceived += update =>
        {
            withdrawn.TrySetResult(update.Withdrawn.Single());
        };
        var run = manager.RunAsync(local, new IPEndPoint(IPAddress.Loopback, 179),
            new BgpOpenMessage(64512, 0, 1, []), 64513, stop.Token);
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(local.LocalEndPoint, token);
            using var stream = client.GetStream();
            byte[] buffer = new byte[4096];
            await ExpectFrameAsync(stream, 1, buffer, token);
            await SendOpenAsync(stream, buffer, 0, token);
            await ExpectFrameAsync(stream, 4, buffer, token);
            await BgpMessageWriter.WriteAsync(stream, 4, buffer, 0, token);
            var header = await ExpectFrameAsync(stream, 2, buffer, token);
            Assert.Equal(announcement, buffer[19..header.Length]);

            byte[] withdrawal = Convert.FromHexString("000418C633640000");
            withdrawal.CopyTo(buffer, BgpMessageHeader.Size);
            await BgpMessageWriter.WriteAsync(stream, 2, buffer, withdrawal.Length, token);
            Assert.Equal(new BgpIpv4Prefix(0xc6336400, 24), await withdrawn.Task.WaitAsync(token));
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

    /// <summary>
    /// A passive peer accepts successive inbound sessions without dialing the reachable remote listener.
    /// </summary>
    [Fact]
    public async Task PassivePeerAcceptsReconnectWithoutDialing()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var local = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var remote = new TcpListener(IPAddress.Loopback, 0);
        remote.Start();
        var clock = new FakeTimeProvider();
        var manager = new BgpPeerSessionManager { Passive = true };
        var established = Channel.CreateUnbounded<bool>();
        manager.Established += (_, outbound) =>
        {
            established.Writer.TryWrite(outbound);
        };
        var run = manager.RunAsync(local, (IPEndPoint)remote.LocalEndpoint,
            new BgpOpenMessage(64512, 0, 1, []), 64513, stop.Token, clock);
        try
        {
            byte[] buffer = new byte[4096];
            Assert.Equal(BgpSessionState.Active, manager.InboundState);
            Assert.Equal(BgpSessionState.Idle, manager.OutboundState);
            for (int session = 0; session < 2; session++)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                Assert.False(remote.Pending());
                using var client = new TcpClient(AddressFamily.InterNetwork);
                await client.ConnectAsync(local.LocalEndPoint, token);
                using var stream = client.GetStream();
                await ExpectFrameAsync(stream, 1, buffer, token);
                await SendOpenAsync(stream, buffer, 0, token);
                await ExpectFrameAsync(stream, 4, buffer, token);
                await BgpMessageWriter.WriteAsync(stream, 4, buffer, 0, token);
                Assert.False(await established.Reader.ReadAsync(token));
                Assert.Equal(BgpSessionState.Established, manager.InboundState);
                Assert.Equal(BgpSessionState.Idle, manager.OutboundState);

                client.Client.Shutdown(SocketShutdown.Send);
                Assert.Null(await BgpMessageReader.ReadAsync(stream, buffer, token));
            }

            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.False(remote.Pending());
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            {
                return run.WaitAsync(token);
            });
            Assert.Equal(BgpSessionState.Idle, manager.InboundState);
            Assert.Equal(BgpSessionState.Idle, manager.OutboundState);
        }
    }

    /// <summary>
    /// Forces the losing connection into OpenConfirm before revealing the preferred OPEN.
    /// After closing the winner, the peer accepts a new outbound connection and confirms it.
    /// </summary>
    /// <param name="localId">Local identifier relative to the scripted peer's identifier (2).</param>
    /// <param name="expectOutbound">Direction both speakers should keep.</param>
    [Theory]
    [InlineData(3, true)]
    [InlineData(1, false)]
    [InlineData(2, false)] // Equal identifiers: peer AS 64513 is greater than local AS 64512.
    public async Task SimultaneousOpenSelectsOneConnectionAndReconnects(uint localId, bool expectOutbound)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var local = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var remote = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        var manager = new BgpPeerSessionManager();
        var established = Channel.CreateUnbounded<bool>();
        manager.Established += (_, outbound) =>
        {
            established.Writer.TryWrite(outbound);
        };
        var run = manager.RunAsync(local, remote.LocalEndPoint, new BgpOpenMessage(64512, 0, localId, []),
            64513, stop.Token, retryInterval: TimeSpan.FromMilliseconds(50));
        try
        {
            using var outboundSocket = await remote.AcceptAsync(token);
            using var outboundStream = new NetworkStream(outboundSocket);
            using var inboundClient = new TcpClient(AddressFamily.InterNetwork);
            await inboundClient.ConnectAsync(local.LocalEndPoint, token);
            using var inboundStream = inboundClient.GetStream();
            var winner = expectOutbound ? outboundStream : inboundStream;
            var loser = expectOutbound ? inboundStream : outboundStream;
            byte[] buffer = new byte[4096];
            await ExpectFrameAsync(loser, 1, buffer, token);
            await ExpectFrameAsync(winner, 1, buffer, token);
            await SendOpenAsync(loser, buffer, 0, token);
            await ExpectFrameAsync(loser, 4, buffer, token);
            Assert.Equal(BgpSessionState.OpenConfirm, expectOutbound ? manager.InboundState : manager.OutboundState);
            // The preferred socket has sent OPEN, but we have not sent its peer OPEN yet.
            await WaitForOpenSentAsync();
            await SendOpenAsync(winner, buffer, 0, token);
            await ExpectFrameAsync(winner, 4, buffer, token);
            var cease = await ExpectFrameAsync(loser, 3, buffer, token);
            Assert.Equal(new byte[] { 6, 7 }, buffer[19..cease.Length]);
            Assert.Null(await BgpMessageReader.ReadAsync(loser, buffer, token));
            await BgpMessageWriter.WriteAsync(winner, 4, buffer, 0, token);
            Assert.Equal(expectOutbound, await established.Reader.ReadAsync(token));
            Assert.Equal(BgpSessionState.Established, expectOutbound ? manager.OutboundState : manager.InboundState);

            var winnerSocket = expectOutbound ? outboundSocket : inboundClient.Client;
            winnerSocket.Shutdown(SocketShutdown.Both);
            using var replacement = await remote.AcceptAsync(token);
            using var replacementStream = new NetworkStream(replacement);
            await ExpectFrameAsync(replacementStream, 1, buffer, token);
            await SendOpenAsync(replacementStream, buffer, 0, token);
            await ExpectFrameAsync(replacementStream, 4, buffer, token);
            await BgpMessageWriter.WriteAsync(replacementStream, 4, buffer, 0, token);
            Assert.True(await established.Reader.ReadAsync(token));
            Assert.False(established.Reader.TryRead(out _));

            async Task WaitForOpenSentAsync()
            {
                while ((expectOutbound ? manager.OutboundState : manager.InboundState) != BgpSessionState.OpenSent)
                {
                    token.ThrowIfCancellationRequested();
                    await Task.Yield();
                }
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

    /// <summary>
    /// Drives keepalive, hold refresh, hold expiry and disabled timers using virtual time.
    /// </summary>
    /// <param name="remoteHold">Peer's advertised hold time; local value is nine seconds.</param>
    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    public async Task EstablishedTimersFollowNegotiatedHold(ushort remoteHold)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var local = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var remote = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        var clock = new FakeTimeProvider();
        var manager = new BgpPeerSessionManager();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = Channel.CreateUnbounded<byte[]>();
        manager.Established += (_, _) =>
        {
            ready.SetResult();
        };
        manager.UpdateReceived += payload =>
        {
            updates.Writer.TryWrite(payload.ToArray());
        };
        var run = manager.RunAsync(local, remote.LocalEndPoint, new BgpOpenMessage(64512, 9, 1, []), 64513, stop.Token, clock);
        try
        {
            using var socket = await remote.AcceptAsync(token);
            using var stream = new NetworkStream(socket);
            byte[] buffer = new byte[4096];
            await ExpectFrameAsync(stream, 1, buffer, token);
            await SendOpenAsync(stream, buffer, remoteHold, token);
            await ExpectFrameAsync(stream, 4, buffer, token);
            await BgpMessageWriter.WriteAsync(stream, 4, buffer, 0, token);
            await ready.Task.WaitAsync(token);
            // Inbound would win an OpenConfirm collision here, but must not displace Established.
            using var duplicate = new TcpClient(AddressFamily.InterNetwork);
            await duplicate.ConnectAsync(local.LocalEndPoint, token);
            using var duplicateStream = duplicate.GetStream();
            await ExpectFrameAsync(duplicateStream, 1, buffer, token);
            await SendOpenAsync(duplicateStream, buffer, remoteHold, token);
            await ExpectFrameAsync(duplicateStream, 3, buffer, token);
            Assert.Equal(new byte[] { 6, 7 }, buffer[19..21]);

            clock.Advance(TimeSpan.FromSeconds(remoteHold == 0 ? 600 : 2));
            if (remoteHold != 0)
            {
                await ExpectFrameAsync(stream, 4, buffer, token);
            }

            Array.Clear(buffer, 19, 4);
            await BgpMessageWriter.WriteAsync(stream, 2, buffer, 4, token);
            Assert.Equal(new byte[4], await updates.Reader.ReadAsync(token));
            if (remoteHold == 0)
            {
                await stop.CancelAsync();
                Assert.Null(await BgpMessageReader.ReadAsync(stream, buffer, token));
            }
            else
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                await ExpectFrameAsync(stream, 4, buffer, token);
                clock.Advance(TimeSpan.FromSeconds(1));
                BgpMessageHeader header;
                do
                {
                    header = await BgpMessageReader.ReadAsync(stream, buffer, token) ?? throw new EndOfStreamException();
                }
                while (header.Type == 4);
                Assert.Equal(new BgpMessageHeader(21, 3), header);
                Assert.Equal(new byte[] { 4, 0 }, buffer[19..21]);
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

    /// <summary>
    /// Sends the scripted peer's OPEN on a candidate.
    /// </summary>
    /// <param name="stream">Candidate connection.</param>
    /// <param name="buffer">Scratch frame storage.</param>
    /// <param name="hold">Advertised hold time.</param>
    /// <param name="token">Test deadline.</param>
    /// <returns>The frame write.</returns>
    private static ValueTask SendOpenAsync(Stream stream, byte[] buffer, ushort hold, CancellationToken token)
    {
        int length = new BgpOpenMessage(64513, hold, 2, []).Write(buffer.AsSpan(19));
        return BgpMessageWriter.WriteAsync(stream, 1, buffer, length, token);
    }

    /// <summary>
    /// Reads the next complete frame and checks its type.
    /// </summary>
    /// <param name="stream">Candidate connection.</param>
    /// <param name="type">Expected wire type.</param>
    /// <param name="buffer">Receive buffer holding the frame on return.</param>
    /// <param name="token">Test deadline.</param>
    /// <returns>The decoded header.</returns>
    private static async Task<BgpMessageHeader> ExpectFrameAsync(Stream stream, byte type, byte[] buffer, CancellationToken token)
    {
        var header = await BgpMessageReader.ReadAsync(stream, buffer, token) ?? throw new EndOfStreamException();
        Assert.Equal(type, header.Type);
        return header;
    }
}
