namespace BgpConsole.Tests;

/// <summary>
/// Checks notification payloads independently of framing or session shutdown.
/// </summary>
public sealed class BgpNotificationMessageTests
{
    /// <summary>
    /// Verifies Bad Peer AS and an unknown error with opaque diagnostic bytes.
    /// </summary>
    /// <param name="hex">Expected wire payload.</param>
    /// <param name="code">Expected error category.</param>
    /// <param name="subcode">Expected reason.</param>
    [Theory]
    [InlineData("0202", 2, 2)]
    [InlineData("FE07AB00CD", 254, 7)]
    public void ReadsAndWritesWirePayload(string hex, byte code, byte subcode)
    {
        byte[] source = Convert.FromHexString(hex);
        var notification = BgpNotificationMessage.Read(source);
        Array.Clear(source);
        Assert.Equal(code, notification.ErrorCode);
        Assert.Equal(subcode, notification.ErrorSubcode);

        byte[] output = new byte[source.Length];
        Assert.Equal(output.Length, notification.Write(output));
        Assert.Equal(Convert.FromHexString(hex), output);
    }

    /// <summary>
    /// Rejects a payload missing either mandatory octet.
    /// </summary>
    /// <param name="hex">Truncated payload.</param>
    [Theory]
    [InlineData("")]
    [InlineData("02")]
    public void RejectsTruncatedPayload(string hex)
    {
        Assert.Throws<InvalidDataException>(() =>
        {
            BgpNotificationMessage.Read(Convert.FromHexString(hex));
        });
    }
}
