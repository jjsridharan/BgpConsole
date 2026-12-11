using System.Net;
using System.Net.Sockets;

namespace BgpConsole.Tests;

public sealed class BgpTcpListenerTests
{
    [Fact]
    public async Task AcceptedConnectionRemainsUsableAfterListenerStops()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        var accept = listener.AcceptAsync(timeout.Token);
        await client.ConnectAsync(listener.LocalEndPoint, timeout.Token);
        using var accepted = await accept;
        listener.Dispose();

        await client.GetStream().WriteAsync(new byte[] { 42 }, timeout.Token);
        var buffer = new byte[1];
        Assert.Equal(1, await accepted.ReceiveAsync(buffer, SocketFlags.None, timeout.Token));
        Assert.Equal(42, buffer[0]);
    }

    [Fact]
    public async Task ShutdownCancelsPendingAcceptAndReleasesPort()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var shutdown = new CancellationTokenSource();
        using var listener = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = listener.LocalEndPoint;
        var accept = listener.AcceptAsync(shutdown.Token).AsTask();

        await shutdown.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accept.WaitAsync(timeout.Token));
        Assert.Equal(shutdown.Token, error.CancellationToken);
        listener.Dispose();

        using var replacement = new BgpTcpListener(endpoint);
        Assert.Equal(endpoint, replacement.LocalEndPoint);
    }
}
