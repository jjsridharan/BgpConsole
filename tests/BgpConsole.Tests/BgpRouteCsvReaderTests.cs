namespace BgpConsole.Tests;

/// <summary>
/// Exercises the route reader through real files rather than calling parser internals.
/// </summary>
public sealed class BgpRouteCsvReaderTests : IDisposable
{
    /// <summary>
    /// Isolated file for this test instance.
    /// </summary>
    private readonly string path = Path.GetTempFileName();

    /// <summary>
    /// Required input header.
    /// </summary>
    private const string Header = "prefix,next_hop,as_path,origin\n";

    /// <summary>
    /// Reads the documented example in order and verifies a fresh enumeration starts at row one.
    /// </summary>
    [Fact]
    public async Task ReadsTypedAnnouncementsFromFile()
    {
        await File.WriteAllTextAsync(path, Header +
            "203.0.113.0/25,192.0.2.1,64512 64496,igp\n" +
            "\"203.0.113.128/25\",192.0.2.1,\"64512  64496\",igp\n" +
            "198.51.100.0/24,192.0.2.2,64513,igp", System.Text.Encoding.UTF8);
        var source = BgpRouteCsvReader.ReadAsync(path);
        var rows = await source.ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.Equal(new BgpIpv4Prefix(0xcb007100, 25), rows[0].Prefix);
        Assert.Equal(new BgpIpv4Prefix(0xcb007180, 25), rows[1].Prefix);
        Assert.Equal(new BgpIpv4Prefix(0xc6336400, 24), rows[2].Prefix);
        Assert.Equal(0xc0000201u, rows[0].NextHop);
        Assert.Equal(0xc0000202u, rows[2].NextHop);
        Assert.Equal(new ushort[] { 64512, 64496 }, rows[1].AsPath.ToArray());
        Assert.Equal(new ushort[] { 64513 }, rows[2].AsPath.ToArray());
        Assert.All(rows, row =>
        {
            Assert.Equal(BgpOrigin.Igp, row.Origin);
        });
        Assert.Equal(rows[0].Prefix, (await source.FirstAsync()).Prefix);
    }

    /// <summary>
    /// A valid row is yielded before a malformed later row raises a location-specific error.
    /// </summary>
    /// <param name="badRow">Invalid record after the first announcement.</param>
    /// <param name="location">Expected column number and name.</param>
    [Theory]
    [InlineData("203.0.113.0/24,192.0.2.1,64512 65536,igp", "column 3 (as_path)")]
    [InlineData("203.0.113.1/24,192.0.2.1,,igp", "column 1 (prefix)")]
    [InlineData("0.0.0.0/0,192.1,,igp", "column 2 (next_hop)")]
    [InlineData("0.0.0.0/0,192.0.2.1,,unknown", "column 4 (origin)")]
    [InlineData("0.0.0.0/0,192.0.2.1,64512", "column 4 (origin)")]
    [InlineData("0.0.0.0/0,192.0.2.1,,igp,extra", "column 4 (origin)")]
    public async Task ReportsBadFieldWithoutSkippingIt(string badRow, string location)
    {
        await File.WriteAllTextAsync(path, Header + "0.0.0.0/0,192.0.2.1,,incomplete\n" + badRow);
        await using var rows = BgpRouteCsvReader.ReadAsync(path).GetAsyncEnumerator();
        Assert.True(await rows.MoveNextAsync());
        Assert.True(rows.Current.AsPath.IsEmpty);
        Assert.Equal(BgpOrigin.Incomplete, rows.Current.Origin);
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await rows.MoveNextAsync();
        });
        Assert.Contains($"{path}: row 3, {location}", error.Message);
    }

    /// <summary>
    /// Validates community and preference values with diagnostics for the actual optional column.
    /// </summary>
    /// <param name="column">Policy attribute name.</param>
    /// <param name="value">Invalid attribute text.</param>
    [Theory]
    [InlineData("communities", "64512:65536")]
    [InlineData("local_pref", "-1")]
    public async Task RejectsMalformedPolicyAttribute(string column, string value)
    {
        await File.WriteAllTextAsync(path, $"prefix,next_hop,as_path,origin,{column}\n0.0.0.0/0,192.0.2.1,,igp,{value}");
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await BgpRouteCsvReader.ReadAsync(path).ToListAsync();
        });
        Assert.Contains($"row 2, column 5 ({column})", error.Message);
    }

    /// <summary>
    /// Verifies batching uses the effective on-wire values rather than merging distinct policy attributes.
    /// </summary>
    [Fact]
    public async Task GroupsOnlyIdenticalPolicyAttributes()
    {
        await File.WriteAllTextAsync(path, """
            prefix,next_hop,as_path,origin,communities,local_pref
            192.0.2.0/24,198.51.100.1,,igp,64512:1,
            192.0.3.0/24,198.51.100.1,,igp,64512:1,100
            192.0.4.0/24,198.51.100.1,,igp,64512:1,0
            192.0.5.0/24,198.51.100.1,,igp,64512:2,0
            """);
        var updates = await new BgpRouteFileSource(path, internalPeer: true).ReadUpdatesAsync().ToListAsync();
        Assert.Equal(3, updates.Count);
        Assert.Equal(2, updates[0].Announced.Count);
        Assert.Equal("00000000", Convert.ToHexString(updates[1].Attributes.Single(a => a.Type == BgpPathAttributeType.LocalPreference).Value.Span));
        Assert.Equal("FC000002", Convert.ToHexString(updates[2].Attributes.Single(a => a.Type == BgpPathAttributeType.Communities).Value.Span));
    }

    /// <summary>
    /// Requires a valid header even when there are no announcements.
    /// </summary>
    [Fact]
    public async Task ValidatesHeaderBeforeReturningEmptyInput()
    {
        await File.WriteAllTextAsync(path, Header);
        Assert.Empty(await BgpRouteCsvReader.ReadAsync(path).ToListAsync());
        await File.WriteAllTextAsync(path, "prefix,as_path,next_hop,origin");
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await BgpRouteCsvReader.ReadAsync(path).ToListAsync();
        });
        Assert.Contains($"{path}: row 1, column 2 (next_hop)", error.Message);
    }

    /// <summary>
    /// Fills one frame exactly and verifies that the next prefix starts a new frame without losing order.
    /// </summary>
    [Fact]
    public async Task BatchesAtStandardFrameBoundary()
    {
        string hosts = string.Concat(Enumerable.Repeat("192.0.2.1/32,192.0.2.2,,egp\n", 811));
        await File.WriteAllTextAsync(path, Header + hosts + "203.0.113.0/24,192.0.2.2,,egp\n0.0.0.0/0,192.0.2.2,,egp");
        var updates = await new BgpRouteFileSource(path).ReadUpdatesAsync().ToListAsync();
        Assert.Equal(2, updates.Count);
        Assert.Equal(812, updates[0].Announced.Count);
        Assert.Equal(4096, updates[0].Write(new byte[4096 - 19]) + 19);
        Assert.Equal(new BgpIpv4Prefix(0, 0), Assert.Single(updates[1].Announced));
    }

    /// <summary>
    /// Preserves the ordered AS path across a segment boundary and an extended attribute length.
    /// </summary>
    [Fact]
    public async Task SplitsLongAsSequenceWithoutAddingAnAs()
    {
        string sequence = string.Join(' ', Enumerable.Range(1, 256));
        await File.WriteAllTextAsync(path, Header + $"203.0.113.0/24,192.0.2.1,{sequence},incomplete");
        var update = await new BgpRouteFileSource(path).ReadUpdatesAsync().SingleAsync();
        byte[] wire = new byte[4096];
        int length = update.Write(wire);
        var decoded = BgpUpdateMessage.Read(wire.AsMemory(0, length));
        var segments = decoded.Attributes[1].ReadTwoOctetAsPath();
        Assert.Equal(2, segments.Count);
        Assert.Equal(255, segments[0].AsNumbers.Length);
        Assert.Equal(255, segments[0].AsNumbers.Span[^1]);
        Assert.Equal((ushort)256, Assert.Single(segments[1].AsNumbers.ToArray()));
    }

    /// <summary>
    /// Reusing valid IPv4 next-hop text does not make it valid for a subsequent IPv6 prefix.
    /// </summary>
    [Fact]
    public async Task CachedIpv4NextHopDoesNotBypassFamilyValidation()
    {
        await File.WriteAllTextAsync(path, Header + "192.0.2.0/24,192.0.2.1,,igp\n2001:db8::/32,192.0.2.1,,igp");
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await new BgpRouteFileSource(path).ReadUpdatesAsync().ToListAsync();
        });
        Assert.Contains("row 3, column 2 (next_hop): expected IPv6 next hop", error.Message);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        File.Delete(path);
    }
}
