namespace BgpConsole.Tests;

/// <summary>
/// Verifies attribute boundaries independently of prefix and UPDATE framing.
/// </summary>
public sealed class BgpPathAttributeTests
{
    /// <summary>
    /// Reads just one attribute and reproduces its exact encoding, even for an unknown type.
    /// </summary>
    /// <param name="hex">Complete wire attribute.</param>
    /// <param name="type">Expected attribute code.</param>
    /// <param name="valueHex">Expected value without the header.</param>
    [Theory]
    [InlineData("40010100", BgpPathAttributeType.Origin, "00")]
    [InlineData("4002040201FC00", BgpPathAttributeType.AsPath, "0201FC00")]
    [InlineData("400304C0000201", BgpPathAttributeType.NextHop, "C0000201")]
    [InlineData("D0FA0001AB", (BgpPathAttributeType)250, "AB")]
    public void ReadsAndWritesOneWireAttribute(string hex, BgpPathAttributeType type, string valueHex)
    {
        byte[] source = Convert.FromHexString(hex + "40010100");
        var attribute = BgpPathAttribute.Read(source, out int consumed);
        Assert.Equal(type, attribute.Type);
        Assert.Equal(Convert.FromHexString(valueHex), attribute.Value.ToArray());
        Assert.Equal(hex.Length / 2, consumed);
        byte[] output = new byte[consumed];
        Assert.Equal(consumed, attribute.Write(output));
        Assert.Equal(Convert.FromHexString(hex), output);
    }

    /// <summary>
    /// Switches to a two-octet length when a value no longer fits in one.
    /// </summary>
    [Fact]
    public void WritesExtendedLengthFor256Bytes()
    {
        var attribute = new BgpPathAttribute(BgpPathAttributeFlags.Optional, (BgpPathAttributeType)250, new byte[256]);
        byte[] output = new byte[260];
        Assert.Equal(260, attribute.Write(output));
        Assert.Equal(Convert.FromHexString("90FA0100"), output[..4]);
        Assert.Equal(256, BgpPathAttribute.Read(output, out _).Value.Length);
    }

    /// <summary>
    /// Rejects incomplete headers and values in either length encoding.
    /// </summary>
    /// <param name="hex">Truncated wire attribute.</param>
    [Theory]
    [InlineData("4001")]
    [InlineData("500100")]
    [InlineData("400304C00002")]
    [InlineData("D0FA010000")]
    public void RejectsTruncatedAttribute(string hex)
    {
        Assert.Throws<InvalidDataException>(() =>
        {
            BgpPathAttribute.Read(Convert.FromHexString(hex), out _);
        });
    }
}
