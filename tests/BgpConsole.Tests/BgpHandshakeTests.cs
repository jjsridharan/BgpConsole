using System.Net;
using System.Net.Sockets;

namespace BgpConsole.Tests;

/// <summary>
/// Exercises the handshake against a scripted peer on loopback.
/// </summary>
public sealed class BgpHandshakeTests
{
    /// <summary>
    /// Drives the exchange one message at a time, checking both the successful path and rejection boundaries.
    /// </summary>
    /// <param name="wrongAs">Whether the peer advertises an unexpected AS.</param>
    /// <param name="invalidKeepalive">Whether the confirmation includes an illegal payload byte.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task EstablishesOnlyAfterValidPeerConfirmation(bool wrongAs, bool invalidKeepalive)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(listener.LocalEndPoint, token);
        using var accepted = await listener.AcceptAsync(token);
        using var local = new NetworkStream(accepted);
        using var remote = client.GetStream();
        var handshake = BgpHandshake.EstablishAsync(local, new BgpOpenMessage(64512, 90, 1, []), 64513, token);
        byte[] buffer = new byte[4096];

        Assert.Equal(new BgpMessageHeader(29, 1), await BgpMessageReader.ReadAsync(remote, buffer, token));
        Assert.Equal(Convert.FromHexString("04FC00005A0000000100"), buffer[19..29]);
        var peer = new BgpOpenMessage(wrongAs ? (ushort)64514 : (ushort)64513, 30, 2, []);
        int length = peer.Write(buffer.AsSpan(BgpMessageHeader.Size));
        await BgpMessageWriter.WriteAsync(remote, 1, buffer, length, token);
        if (wrongAs)
        {
            Assert.Equal(new BgpMessageHeader(21, 3), await BgpMessageReader.ReadAsync(remote, buffer, token));
            Assert.Equal(new byte[] { 2, 2 }, buffer[19..21]);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
            {
                return handshake;
            });
            accepted.Shutdown(SocketShutdown.Send);
            Assert.Null(await BgpMessageReader.ReadAsync(remote, buffer, token));
            return;
        }

        Assert.Equal(new BgpMessageHeader(19, 4), await BgpMessageReader.ReadAsync(remote, buffer, token));
        Assert.False(handshake.IsCompleted);
        await BgpMessageWriter.WriteAsync(remote, 4, buffer, invalidKeepalive ? 1 : 0, token);
        if (invalidKeepalive)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
            {
                return handshake;
            });
            return;
        }

        var establishedPeer = await handshake;
        Assert.Equal(peer.Identifier, establishedPeer.Identifier);
        Assert.Equal(peer.HoldTime, establishedPeer.HoldTime);
    }

    /// <summary>
    /// A peer can reject us before its OPEN or instead of confirming with KEEPALIVE.
    /// </summary>
    /// <param name="afterOpen">Whether the peer already sent a valid OPEN.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PeerNotificationEndsExchangeWithoutReply(bool afterOpen)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(listener.LocalEndPoint, token);
        using var accepted = await listener.AcceptAsync(token);
        using var local = new NetworkStream(accepted);
        using var remote = client.GetStream();
        var handshake = BgpHandshake.EstablishAsync(local, new BgpOpenMessage(64512, 90, 1, []), 64513, token);
        byte[] buffer = new byte[4096];
        Assert.Equal(new BgpMessageHeader(29, 1), await BgpMessageReader.ReadAsync(remote, buffer, token));
        if (afterOpen)
        {
            int length = new BgpOpenMessage(64513, 30, 2, []).Write(buffer.AsSpan(BgpMessageHeader.Size));
            await BgpMessageWriter.WriteAsync(remote, 1, buffer, length, token);
            Assert.Equal(new BgpMessageHeader(19, 4), await BgpMessageReader.ReadAsync(remote, buffer, token));
        }

        var payload = afterOpen ? new byte[] { 1, 3, 0xfe } : new byte[] { 2, 2 };
        payload.CopyTo(buffer, BgpMessageHeader.Size);
        await BgpMessageWriter.WriteAsync(remote, 3, buffer, payload.Length, token);
        var error = await Assert.ThrowsAsync<BgpNotificationException>(() =>
        {
            return handshake;
        });
        Assert.Equal(payload[0], error.Notification.ErrorCode);
        Assert.Equal(payload[1], error.Notification.ErrorSubcode);
        Assert.Equal(payload[2..], error.Notification.Data.ToArray());
        accepted.Shutdown(SocketShutdown.Send);
        Assert.Null(await BgpMessageReader.ReadAsync(remote, buffer, token));
    }
}
