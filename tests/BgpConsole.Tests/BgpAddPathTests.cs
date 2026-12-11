using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace BgpConsole.Tests;

/// <summary>
/// Independent wire examples of per-path announcements and withdrawals.
/// </summary>
public sealed class BgpAddPathTests
{
    /// <summary>
    /// The peer asks to receive identified IPv4 paths and send identified IPv6 paths on the same connection.
    /// </summary>
    [Fact]
    public async Task EstablishedSessionUsesOppositeDirectionsPerFamily()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var local = new BgpTcpListener(new IPEndPoint(IPAddress.Loopback, 0));
        var sends = Channel.CreateUnbounded<BgpUpdateMessage>();
        var received = Channel.CreateUnbounded<uint>();
        var mode = new TaskCompletionSource<BgpAddPathFamilies>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new BgpPeerSessionManager
        {
            Passive = true,
            SessionUpdates = (families, cancellation) =>
            {
                mode.SetResult(families);
                return sends.Reader.ReadAllAsync(cancellation);
            },
        };
        manager.DecodedUpdateReceived += update =>
        {
            foreach (var id in BgpIpv6Unicast.DecodePaths(update.Attributes.Single()).PathIds!)
            {
                received.Writer.TryWrite(id);
            }
        };
        var localOpen = new BgpOpenMessage(64512, 0, 1, [new(1, Convert.FromHexString("00020001")),
            new(69, Convert.FromHexString("0001010300020103"))]);
        var run = manager.RunAsync(local, new IPEndPoint(IPAddress.Loopback, 179), localOpen, 64513, stop.Token);
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(local.LocalEndPoint, token);
            using var stream = client.GetStream();
            byte[] buffer = new byte[4096];
            await BgpMessageReader.ReadAsync(stream, buffer, token);
            var peer = new BgpOpenMessage(64513, 0, 2, [new(1, Convert.FromHexString("00020001")),
                new(69, Convert.FromHexString("0001010100020102"))]);
            int length = peer.Write(buffer.AsSpan(19));
            await BgpMessageWriter.WriteAsync(stream, 1, buffer, length, token);
            Assert.Equal(new BgpMessageHeader(19, 4), await BgpMessageReader.ReadAsync(stream, buffer, token));
            await BgpMessageWriter.WriteAsync(stream, 4, buffer, 0, token);
            Assert.Equal(BgpAddPathFamilies.Ipv4, await mode.Task.WaitAsync(token));
            await sends.Writer.WriteAsync(new([new BgpIpv4Prefix(0xcb007100, 24) { PathId = 100 }], [], []), token);
            Assert.Equal(new BgpMessageHeader(31, 2), await BgpMessageReader.ReadAsync(stream, buffer, token));
            Assert.Equal(Convert.FromHexString("00080000006418CB00710000"), buffer[19..31]);

            var withdrawal = Convert.FromHexString("00000013800F10000201000000C84020010DB800010000");
            withdrawal.CopyTo(buffer, 19);
            await BgpMessageWriter.WriteAsync(stream, 2, buffer, withdrawal.Length, token);
            Assert.Equal(200u, await received.Reader.ReadAsync(token));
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
    /// Withdraws ID 100 and advertises ID 200 for the same classic IPv4 prefix.
    /// </summary>
    [Fact]
    public void ClassicIpv4IdsFollowEveryNlri()
    {
        var wire = Convert.FromHexString("00080000006418CB00710012400101004002040201FC00400304C0000201000000C818CB0071");
        var update = BgpUpdateMessage.Read(wire, BgpAddPathFamilies.Ipv4);
        Assert.Equal(100u, Assert.Single(update.Withdrawn).PathId);
        Assert.Equal(200u, Assert.Single(update.Announced).PathId);
        byte[] output = new byte[wire.Length];
        Assert.Equal(wire.Length, update.Write(output, BgpAddPathFamilies.Ipv4));
        Assert.Equal(wire, output);
    }

    /// <summary>
    /// Checks MP withdrawals including zero and maximum identifiers, independently of next-hop AFI.
    /// </summary>
    /// <param name="ipv4">Select IPv4 NLRI instead of IPv6.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MpWithdrawalsRetainIds(bool ipv4)
    {
        IPNetwork prefix = IPNetwork.Parse(ipv4 ? "203.0.113.0/24" : "2001:db8:1::/48");
        uint[] ids = [0, uint.MaxValue];
        var attribute = ipv4 ? BgpIpv6Unicast.EncodeIpv4([prefix, prefix], pathIds: ids)
            : BgpIpv6Unicast.Encode([prefix, prefix], pathIds: ids);
        var update = new BgpUpdateMessage([], [attribute], []);
        var families = ipv4 ? BgpAddPathFamilies.Ipv4 : BgpAddPathFamilies.Ipv6;
        var expected = Convert.FromHexString(ipv4 ? "00000016800F130001010000000018CB0071FFFFFFFF18CB0071"
            : "0000001C800F19000201000000003020010DB80001FFFFFFFF3020010DB80001");
        byte[] buffer = new byte[expected.Length];
        Assert.Equal(expected.Length, update.Write(buffer, families));
        Assert.Equal(expected, buffer);
        var decoded = BgpIpv6Unicast.DecodePaths(BgpUpdateMessage.Read(buffer, families).Attributes.Single());
        Assert.Equal(ids, decoded.PathIds);
        Assert.Equal(new[] { prefix, prefix }, decoded.Prefixes);
    }

    /// <summary>
    /// A four-byte identifier without the following prefix length cannot be interpreted as default NLRI.
    /// </summary>
    [Fact]
    public void RejectsTruncatedIdentifiedPrefix()
    {
        Assert.Throws<InvalidDataException>(() =>
        {
            BgpUpdateMessage.Read(Convert.FromHexString("0000000000000064"), BgpAddPathFamilies.Ipv4);
        });
        var attr = new BgpPathAttribute(BgpPathAttributeFlags.Optional, BgpPathAttributeType.MpUnreach,
            Convert.FromHexString("00020100000064")) { HasPathIdentifiers = true };
        Assert.Throws<InvalidDataException>(() =>
        {
            BgpIpv6Unicast.DecodePaths(attr);
        });
    }

    /// <summary>
    /// Tests negotiated CSV batching at full size for both families and IPv4 with IPv6 next hops.
    /// </summary>
    /// <param name="prefix">Repeated network.</param>
    /// <param name="hop">Route next hop.</param>
    /// <param name="family">Outbound path-ID layout.</param>
    [Theory]
    [InlineData("198.51.100.1/32", "192.0.2.1", BgpAddPathFamilies.Ipv4)]
    [InlineData("198.51.100.1/32", "2001:db8::1", BgpAddPathFamilies.Ipv4)]
    [InlineData("2001:db8::2/128", "2001:db8::1", BgpAddPathFamilies.Ipv6)]
    public async Task CsvBatchAccountsForEveryPathId(string prefix, string hop, BgpAddPathFamilies family)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path, Enumerable.Range(0, 1000).Select(i =>
            {
                return $"{prefix},{hop},64512,igp,{i}";
            }).Prepend("prefix,next_hop,as_path,origin,path_id"));
            int seen = 0, frames = 0;
            byte[] buffer = new byte[4096 - 19];
            await foreach (var update in new BgpRouteFileSource(path).ReadUpdatesAsync(family, default))
            {
                int size = update.Write(buffer, family);
                var decoded = BgpUpdateMessage.Read(buffer.AsMemory(0, size), family);
                if (decoded.Announced.Count == 0)
                {
                    foreach (uint id in BgpIpv6Unicast.DecodePaths(decoded.Attributes[0]).PathIds!)
                    {
                        Assert.Equal((uint)seen++, id);
                    }
                }
                else
                {
                    foreach (var network in decoded.Announced)
                    {
                        Assert.Equal((uint)seen++, network.PathId);
                    }
                }
                frames++;
            }
            Assert.Equal(1000, seen);
            Assert.True(frames > 1);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
