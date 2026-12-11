namespace BgpConsole;

/// <summary>
/// Per-family delay in seconds from successful completion of the initial load:
/// null withholds the marker, zero sends immediately, positive values delay it.
/// </summary>
/// <param name="Ipv4DelaySeconds">Delay for classic IPv4 unicast.</param>
/// <param name="Ipv6DelaySeconds">Delay for negotiated MP IPv6 unicast.</param>
public sealed record BgpEndOfRib(int? Ipv4DelaySeconds = null, int? Ipv6DelaySeconds = null)
{
    /// <summary>
    /// Recognizes an empty UPDATE or an UPDATE containing only an empty IPv6 MP_UNREACH.
    /// </summary>
    /// <param name="payload">One UPDATE payload without its common header.</param>
    /// <returns>The marker family, or null for a route-bearing or unrelated UPDATE.</returns>
    internal static BgpAfi? ReadFamily(ReadOnlyMemory<byte> payload)
    {
        var bytes = payload.Span;
        if (bytes.SequenceEqual((ReadOnlySpan<byte>)[0, 0, 0, 0]))
        {
            return BgpAfi.Ipv4;
        }
        // A sole MP_UNREACH attribute can have either a short or an extended attribute length.
        if (bytes.Length is 10 or 11 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0 &&
            bytes[3] == bytes.Length - 4 && bytes[5] == (byte)BgpPathAttributeType.MpUnreach)
        {
            var attr = BgpPathAttribute.Read(payload[4..], out int consumed);
            if (consumed == payload.Length - 4 && attr.IsIpv6Unicast && attr.Value.Length == 3 &&
                (attr.Flags & ~BgpPathAttributeFlags.ExtendedLength) == BgpPathAttributeFlags.Optional)
            {
                return BgpAfi.Ipv6;
            }
        }
        return null;
    }

    /// <summary>
    /// Checks that configured delays can be scheduled by the .NET timer.
    /// </summary>
    internal void Validate()
    {
        const int maxSeconds = (int)((uint.MaxValue - 1) / 1000);
        if (Ipv4DelaySeconds is < 0 or > maxSeconds || Ipv6DelaySeconds is < 0 or > maxSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(BgpEndOfRib), $"EOR delays must be null or 0 through {maxSeconds} seconds.");
        }
    }

    /// <summary>
    /// Sends eligible markers through a single writer, earliest deadline first. Equal delays send IPv4 first.
    /// </summary>
    /// <param name="ipv6">Whether this connection negotiated IPv6 unicast.</param>
    /// <param name="write">Serializes and completes a local UPDATE write on this connection.</param>
    /// <param name="clock">Clock shared with session timers.</param>
    /// <param name="token">Cancels outstanding deadlines when this session ends.</param>
    internal async Task SendAsync(bool ipv6, Func<BgpUpdateMessage, ValueTask> write, TimeProvider clock, CancellationToken token)
    {
        var start = clock.GetTimestamp();
        int? v6 = ipv6 ? Ipv6DelaySeconds : null;
        if (v6 < Ipv4DelaySeconds)
        {
            await Send(BgpAfi.Ipv6, v6);
            await Send(BgpAfi.Ipv4, Ipv4DelaySeconds);
        }
        else
        {
            await Send(BgpAfi.Ipv4, Ipv4DelaySeconds);
            await Send(BgpAfi.Ipv6, v6);
        }

        async ValueTask Send(BgpAfi family, int? delay)
        {
            if (delay is not int seconds)
            {
                return;
            }
            var remaining = TimeSpan.FromSeconds(seconds) - clock.GetElapsedTime(start);
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining, clock, token);
            }
            token.ThrowIfCancellationRequested();
            await write(family == BgpAfi.Ipv4 ? new([], [], []) : new([], [BgpIpv6Unicast.Encode([])], []));
        }
    }
}
