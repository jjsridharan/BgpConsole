namespace BgpConsole.Tests;

/// <summary>
/// Verifies BGP-4 OPEN fields and nested capability lengths against wire examples.
/// </summary>
public sealed class BgpOpenMessageTests
{
    /// <summary>
    /// Checks the ten-byte OPEN without optional parameters.
    /// </summary>
    [Fact]
    public void ReadsAndWritesMinimalOpen()
    {
        byte[] wire = Convert.FromHexString("04FC00005AC000020100");
        var message = BgpOpenMessage.Read(wire);
        Assert.Equal(64512, message.MyAs);
        Assert.Equal(90, message.HoldTime);
        Assert.Equal(0xc0000201u, message.Identifier);
        Assert.Empty(message.Capabilities);

        byte[] output = new byte[10];
        Assert.Equal(10, message.Write(output));
        Assert.Equal(wire, output);
    }

    /// <summary>
    /// Reads separate capability parameters and writes their entries together without dropping unknown codes.
    /// </summary>
    [Fact]
    public void PreservesCapabilitiesAcrossParameterGroups()
    {
        byte[] wire = Convert.FromHexString("04FC00005AC00002010F02060104000100010205C801AB0200");
        var message = BgpOpenMessage.Read(wire);
        Array.Clear(wire);
        Assert.Equal(3, message.Capabilities.Count);
        Assert.Equal(200, message.Capabilities[1].Code);
        Assert.Equal(new byte[] { 0xab }, message.Capabilities[1].Value.ToArray());

        byte[] output = new byte[23];
        Assert.Equal(output.Length, message.Write(output));
        Assert.Equal(Convert.FromHexString("04FC00005AC00002010D020B010400010001C801AB0200"), output);
    }

    /// <summary>
    /// Rejects inconsistent lengths at the payload, parameter, and capability boundaries.
    /// </summary>
    /// <param name="options">Optional length octet and following wire bytes.</param>
    [Theory]
    [InlineData("0102")]
    [InlineData("020201")]
    [InlineData("0402020101")]
    [InlineData("0000")]
    public void RejectsMalformedOptions(string options)
    {
        byte[] wire = Convert.FromHexString("04FC00005AC0000201" + options);
        Assert.Throws<InvalidDataException>(() =>
        {
            BgpOpenMessage.Read(wire);
        });
    }
}
