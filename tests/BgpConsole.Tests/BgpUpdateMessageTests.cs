namespace BgpConsole.Tests;

/// <summary>
/// Checks complete UPDATE payloads against independently specified wire bytes.
/// </summary>
public sealed class BgpUpdateMessageTests
{
    /// <summary>
    /// Withdraws one prefix and announces two others sharing a single attribute block.
    /// </summary>
    [Fact]
    public void ReadsAndWritesMixedUpdate()
    {
        byte[] wire = Convert.FromHexString("000418C633640012400101004002040201FC00400304C000020118CB007119CB007280");
        var update = BgpUpdateMessage.Read(wire);

        Assert.Equal(new BgpIpv4Prefix(0xc6336400, 24), Assert.Single(update.Withdrawn));
        Assert.Equal(3, update.Attributes.Count);
        Assert.Equal(BgpOrigin.Igp, update.Attributes[0].ReadOrigin());
        Assert.Equal(new ushort[] { 64512 }, Assert.Single(update.Attributes[1].ReadTwoOctetAsPath()).AsNumbers.ToArray());
        Assert.Equal("192.0.2.1", update.Attributes[2].ReadNextHop().ToString());
        Assert.Equal(new[] { new BgpIpv4Prefix(0xcb007100, 24), new BgpIpv4Prefix(0xcb007280, 25) }, update.Announced);
        byte[] buffer = new byte[wire.Length + 1];
        buffer[^1] = 0xff;
        Assert.Equal(wire.Length, update.Write(buffer));
        Assert.Equal(wire, buffer[..^1]);
        Assert.Equal(0xff, buffer[^1]);
    }

    /// <summary>
    /// Distinguishes a withdrawal of the default route from an empty End-of-RIB marker.
    /// </summary>
    /// <param name="hex">Complete payload with no attributes or announcements.</param>
    /// <param name="withdrawalCount">Expected number of withdrawn prefixes.</param>
    [Theory]
    [InlineData("0001000000", 1)]
    [InlineData("00000000", 0)]
    public void ReadsAndWritesWithdrawalOrEndOfRib(string hex, int withdrawalCount)
    {
        byte[] wire = Convert.FromHexString(hex);
        var update = BgpUpdateMessage.Read(wire);
        Assert.Equal(withdrawalCount, update.Withdrawn.Count);
        Assert.Empty(update.Attributes);
        Assert.Empty(update.Announced);
        byte[] buffer = new byte[wire.Length];
        Assert.Equal(wire.Length, update.Write(buffer));
        Assert.Equal(wire, buffer);
    }

    /// <summary>
    /// A truncated prefix or attribute must not borrow bytes from the neighboring section.
    /// </summary>
    /// <param name="hex">Payload with an invalid section or element boundary.</param>
    [Theory]
    [InlineData("0000")]
    [InlineData("00050000")]
    [InlineData("0001180000")]
    [InlineData("0000000340010100")]
    [InlineData("0000000018CB")]
    public void RejectsMalformedSections(string hex)
    {
        Assert.Throws<InvalidDataException>(() =>
        {
            BgpUpdateMessage.Read(Convert.FromHexString(hex));
        });
    }
}
