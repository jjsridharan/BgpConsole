using System.Buffers.Binary;
using System.Globalization;

namespace BgpConsole;

/// <summary>
/// LOCAL_PREF and standard four-octet COMMUNITIES (not extended or large communities).
/// </summary>
internal static class BgpRoutePolicyAttributes
{
    /// <summary>
    /// Initial preference for an iBGP advertisement with no explicit preference.
    /// </summary>
    internal const uint DefaultLocalPref = 100;

    /// <summary>
    /// Applies the session LOCAL_PREF rule to caller-supplied UPDATEs as well as file batches.
    /// Pure withdrawals and EOR markers never need a default preference.
    /// </summary>
    /// <param name="update">Prepared UPDATE.</param>
    /// <param name="internalPeer">Whether the established peers have the same AS.</param>
    /// <returns>The original UPDATE if already correct, or one with adjusted attributes.</returns>
    internal static BgpUpdateMessage ForPeer(BgpUpdateMessage update, bool internalPeer)
    {
        bool announces = update.Announced.Count != 0;
        bool hasPreference = false;
        foreach (var attribute in update.Attributes)
        {
            announces |= attribute.Type == BgpPathAttributeType.MpReach;
            hasPreference |= attribute.Type == BgpPathAttributeType.LocalPreference;
        }
        if (internalPeer && announces && !hasPreference)
        {
            return update with { Attributes = [.. update.Attributes, Preference(DefaultLocalPref)] };
        }
        if (hasPreference && (!internalPeer || !announces))
        {
            return update with { Attributes = update.Attributes.Where(attribute =>
            {
                return attribute.Type != BgpPathAttributeType.LocalPreference;
            }).ToArray() };
        }
        return update;
    }

    /// <summary>
    /// Parses a standard community in decimal high:low notation.
    /// </summary>
    /// <param name="text">Two unsigned 16-bit components.</param>
    /// <param name="value">Packed wire value on success.</param>
    /// <returns>Whether both components are valid.</returns>
    internal static bool TryCommunity(ReadOnlySpan<char> text, out uint value)
    {
        value = 0;
        int colon = text.IndexOf(':');
        if (colon < 0 || !ushort.TryParse(text[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out ushort high) ||
            !ushort.TryParse(text[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out ushort low))
        {
            return false;
        }
        value = ((uint)high << 16) | low;
        return true;
    }

    /// <summary>
    /// Encodes the well-known transitive preference attribute.
    /// </summary>
    /// <param name="value">Unsigned local preference.</param>
    /// <returns>Encoded attribute.</returns>
    internal static BgpPathAttribute Preference(uint value)
    {
        byte[] bytes = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new(BgpPathAttributeFlags.Transitive, BgpPathAttributeType.LocalPreference, bytes);
    }

    /// <summary>
    /// Encodes the optional transitive communities attribute.
    /// </summary>
    /// <param name="values">Nonempty list of packed communities.</param>
    /// <returns>Encoded attribute.</returns>
    internal static BgpPathAttribute Communities(ReadOnlySpan<uint> values)
    {
        byte[] bytes = new byte[checked(values.Length * sizeof(uint))];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * sizeof(uint)), values[i]);
        }
        return new(BgpPathAttributeFlags.Optional | BgpPathAttributeFlags.Transitive, BgpPathAttributeType.Communities, bytes);
    }
}
