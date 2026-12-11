using System.Net;
using System.Net.Sockets;

namespace BgpConsole;

/// <summary>
/// Accepts inbound TCP connections without establishing a BGP session.
/// </summary>
public sealed class BgpTcpListener : IDisposable
{
    /// <summary>
    /// The listening socket owned by this instance; accepted sockets belong to the caller.
    /// </summary>
    private readonly Socket listener;

    /// <summary>
    /// Binds to the supplied local endpoint and starts listening.
    /// </summary>
    /// <param name="localEndPoint">Local address and port; port zero requests an available port.</param>
    public BgpTcpListener(IPEndPoint localEndPoint)
    {
        ArgumentNullException.ThrowIfNull(localEndPoint);
        listener = new Socket(localEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            listener.Bind(localEndPoint);
            listener.Listen();
            LocalEndPoint = (IPEndPoint)listener.LocalEndPoint!;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gets the bound endpoint, including the port assigned by the operating system.
    /// </summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>
    /// Accepts one inbound TCP connection.
    /// </summary>
    /// <param name="cancellationToken">Cancels this accept without stopping the listener.</param>
    /// <returns>The connected socket, which the caller must dispose.</returns>
    public ValueTask<Socket> AcceptAsync(CancellationToken cancellationToken = default)
    {
        return listener.AcceptAsync(cancellationToken);
    }

    /// <summary>
    /// Stops listening and interrupts pending accepts without closing sockets already handed off.
    /// </summary>
    public void Dispose()
    {
        listener.Dispose();
    }
}
