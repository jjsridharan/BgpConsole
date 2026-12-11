using System.Net;

namespace BgpConsole.Tests;

/// <summary>
/// Exercises value decoding with wire attributes independent of the encoder.
/// </summary>
public sealed class BgpPathAttributeValuesTests
{
    /// <summary>
    /// Reads ORIGIN, IPv4 NEXT_HOP, and an AS_PATH with two different segment kinds.
    /// </summary>
    [Fact]
    public void DecodesAnnouncementAttributes()
    {
        Assert.Equal(BgpOrigin.Incomplete, Parse("40010102").ReadOrigin());
        Assert.Equal(IPAddress.Parse("192.0.2.1"), Parse("400304C0000201").ReadNextHop());
        var path = Parse("40020A0202FC00FC010101FDE8").ReadTwoOctetAsPath();
        Assert.Equal(2, path.Count);
        Assert.Equal(BgpAsSegmentType.Sequence, path[0].Type);
        Assert.Equal(new ushort[] { 64512, 64513 }, path[0].AsNumbers.ToArray());
        Assert.Equal(BgpAsSegmentType.Set, path[1].Type);
        Assert.Equal(new ushort[] { 65000 }, path[1].AsNumbers.ToArray());
        Assert.Empty(Parse("400200").ReadTwoOctetAsPath());
    }

    /// <summary>
    /// Rejects malformed known values even when the surrounding attribute envelope is complete.
    /// </summary>
    /// <param name="hex">Complete attribute with an invalid value or flags.</param>
    [Theory]
    [InlineData("40010103")]
    [InlineData("400100")]
    [InlineData("C0010100")]
    [InlineData("400303C00002")]
    [InlineData("40020102")]
    [InlineData("4002020200")]
    [InlineData("4002040301FC00")]
    [InlineData("4002040202FC00")]
    public void RejectsMalformedValue(string hex)
    {
        var attribute = Parse(hex);
        Assert.Throws<InvalidDataException>(() =>
        {
            switch (attribute.Type)
            {
                case BgpPathAttributeType.Origin:
                    attribute.ReadOrigin();
                    break;
                case BgpPathAttributeType.NextHop:
                    attribute.ReadNextHop();
                    break;
                default:
                    attribute.ReadTwoOctetAsPath();
                    break;
            }
        });
    }

    /// <summary>
    /// Reads an attribute from its hex wire representation.
    /// </summary>
    /// <param name="hex">Header and value octets.</param>
    /// <returns>The parsed envelope.</returns>
    private static BgpPathAttribute Parse(string hex)
    {
        return BgpPathAttribute.Read(Convert.FromHexString(hex), out _);
    }
}
