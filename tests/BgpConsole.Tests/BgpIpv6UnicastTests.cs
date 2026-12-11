using System.Net;

namespace BgpConsole.Tests;

/// <summary>
/// Exercises MP-BGP boundaries independently of session negotiation.
/// </summary>
public sealed class BgpIpv6UnicastTests
{
    /// <summary>
    /// A global plus link-local next hop does not change the NLRI width from IPv4 to IPv6.
    /// </summary>
    [Fact]
    public void ReadsIpv4NlriWithTwoIpv6NextHops()
    {
        var wire = Convert.FromHexString("0001012020010DB8000000000000000000000001FE8000000000000000000000000000010019CB0071FF");
        var (hops, prefixes) = BgpIpv6Unicast.DecodeIpv4(new(BgpPathAttributeFlags.Optional, BgpPathAttributeType.MpReach, wire));
        Assert.Equal(new[] { IPAddress.Parse("2001:db8::1"), IPAddress.Parse("fe80::1") }, hops);
        Assert.Equal(IPNetwork.Parse("203.0.113.128/25"), Assert.Single(prefixes));
    }

    /// <summary>
    /// A partially filled final prefix octet is masked, and both IPv6 next hops survive decoding.
    /// </summary>
    [Fact]
    public void ReadsGlobalAndLinkLocalNextHopsAndPartialPrefix()
    {
        var wire = Convert.FromHexString("0002012020010DB8000000000000000000000001FE800000000000000000000000000001002120010DB8FF");
        var (hops, prefixes) = BgpIpv6Unicast.Decode(new(BgpPathAttributeFlags.Optional, BgpPathAttributeType.MpReach, wire));
        Assert.Equal(new[] { IPAddress.Parse("2001:db8::1"), IPAddress.Parse("fe80::1") }, hops);
        Assert.Equal(IPNetwork.Parse("2001:db8:8000::/33"), Assert.Single(prefixes));
    }

    /// <summary>
    /// Rejects truncated IPv6 next hops and NLRI rather than producing partial route rows.
    /// </summary>
    /// <param name="type">MP attribute kind.</param>
    /// <param name="hex">Malformed wire value.</param>
    [Theory]
    [InlineData(BgpPathAttributeType.MpReach, "0002011020")]
    [InlineData(BgpPathAttributeType.MpUnreach, "00020181")]
    [InlineData(BgpPathAttributeType.MpUnreach, "000201302001")]
    public void RejectsMalformedMpAttribute(BgpPathAttributeType type, string hex)
    {
        Assert.Throws<InvalidDataException>(() =>
        {
            BgpIpv6Unicast.Decode(new(BgpPathAttributeFlags.Optional, type, Convert.FromHexString(hex)));
        });
    }

    /// <summary>
    /// Counts extended MP attribute headers when splitting maximum-sized IPv6 batches.
    /// </summary>
    [Fact]
    public async Task Ipv6BatchesStayWithinStandardWireLimit()
    {
        string path = Path.GetTempFileName();
        try
        {
            string rows = string.Concat(Enumerable.Repeat("2001:db8::1/128,2001:db8::2,64512,igp\n", 240));
            await File.WriteAllTextAsync(path, "prefix,next_hop,as_path,origin\n" + rows);
            var updates = await new BgpRouteFileSource(path).ReadUpdatesAsync().ToListAsync();
            Assert.Equal(2, updates.Count);
            byte[] buffer = new byte[4096 - 19];
            int total = 0;
            foreach (var update in updates)
            {
                int length = update.Write(buffer);
                var mp = BgpUpdateMessage.Read(buffer.AsMemory(0, length)).Attributes[0];
                total += BgpIpv6Unicast.Decode(mp).Prefixes.Count;
            }
            Assert.Equal(240, total);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
