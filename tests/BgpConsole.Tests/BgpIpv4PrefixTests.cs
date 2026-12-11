namespace BgpConsole.Tests;

/// <summary>
/// Checks IPv4 prefix encoding independently of UPDATE framing and path attributes.
/// </summary>
public sealed class BgpIpv4PrefixTests
{
    /// <summary>
    /// Decodes one prefix from a sequence and writes only its canonical wire representation.
    /// </summary>
    /// <param name="wire">Incoming prefix bytes.</param>
    /// <param name="network">Expected canonical network address.</param>
    /// <param name="length">Expected number of network bits.</param>
    /// <param name="canonical">Expected outgoing bytes, with padding bits cleared.</param>
    [Theory]
    [InlineData("00", 0u, 0, "00")]
    [InlineData("18CB0071", 0xcb007100u, 24, "18CB0071")]
    [InlineData("19CB0071FF", 0xcb007180u, 25, "19CB007180")]
    [InlineData("20CB0071FF", 0xcb0071ffu, 32, "20CB0071FF")]
    public void ReadsAndWritesOnePrefix(string wire, uint network, byte length, string canonical)
    {
        byte[] source = Convert.FromHexString(wire + "00");
        var prefix = BgpIpv4Prefix.Read(source, out int consumed);
        Assert.Equal(network, prefix.Address);
        Assert.Equal(length, prefix.Length);
        Assert.Equal(source.Length - 1, consumed);

        byte[] output = new byte[source.Length];
        output[^1] = 0xab;
        Assert.Equal(consumed, prefix.Write(output));
        Assert.Equal(Convert.FromHexString(canonical + "AB"), output);
    }

    /// <summary>
    /// Rejects missing lengths, impossible IPv4 lengths and incomplete address bytes.
    /// </summary>
    /// <param name="wire">Malformed prefix.</param>
    [Theory]
    [InlineData("")]
    [InlineData("210000000000")]
    [InlineData("19CB0071")]
    public void RejectsMalformedPrefix(string wire)
    {
        Assert.Throws<InvalidDataException>(() =>
        {
            BgpIpv4Prefix.Read(Convert.FromHexString(wire), out _);
        });
    }
}
