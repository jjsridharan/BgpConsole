# 05. Negotiate optional features

## IPv6 unicast

Set `"capabilities": ["ipv6-unicast"]` on **both** peers. Add an IPv6 row
to the same route CSV, for example `2001:db8:1::/48,2001:db8::1,64512,igp`.
Native IPv6 routes need an IPv6 next hop. The sender batches matching IPv6
prefixes into MP_REACH_NLRI rather than the classic IPv4 sections. If either
OPEN omits the IPv6 family, the sender skips IPv6 batches with a warning and
continues sending IPv4. Negotiation starts afresh on reconnect.

The receive dump decodes MP_REACH and MP_UNREACH (including a 32-byte
global/link-local next-hop pair). The session API can send explicit IPv6
withdrawals using `BgpIpv6Unicast.Encode(prefixes)`; CSV remains announcements
only.

## IPv4 prefixes with IPv6 next hops

For bidirectional exchange, set `"capabilities": ["ipv4-unicast", "extended-next-hop"]`
on both peers. A row such as `198.51.100.0/24,2001:db8::1,64512,igp` now sends
IPv4 NLRI (AFI 1, SAFI 1) inside MP_REACH with a 16-byte IPv6 next hop. The
TCP transport may be IPv4 or IPv6; native `ipv6-unicast` is not required.
MP IPv4 must be mutual. Extended Next Hop is **directional**: the receiver
must advertise capability 5 with tuple `(1, 1, 2)`. If the peer does not,
the sender skips those batches rather than silently changing the next hop.
Classic IPv4 rows still use NEXT_HOP and the trailing NLRI. IPv4 MP_UNREACH
withdrawals have no next hop and need only the negotiated MP IPv4 family.

## Multiple paths to the same prefix (RFC 7911)

Set `addPath` independently on each peer. Sending requires local `send` and
remote `receive` for the **same AFI/SAFI**; receiving requires the reverse.
Directions are recalculated on reconnect. IPv4 NLRI with an IPv6 next hop
uses the IPv4 path-ID mode. ADD-PATH does not itself enable an MP family.

```csv
prefix,next_hop,as_path,origin,path_id
198.51.100.0/24,192.0.2.1,64512,igp,100
198.51.100.0/24,192.0.2.2,64513,igp,200
2001:db8:1::/48,2001:db8::1,64512,igp,100
2001:db8:1::/48,2001:db8::2,64513,igp,200
```

With IPv4 ADD-PATH negotiated, withdrawing one path does not withdraw the
other path to the same prefix:

```mermaid
sequenceDiagram
    participant S as Sender
    participant R as Receiver
    Note over S,R: Prefix 198.51.100.0/24
    S->>R: Announce path 100 via 192.0.2.1
    S->>R: Announce path 200 via 192.0.2.2
    S->>R: Withdraw path 100
    Note over R: Path 200 was not withdrawn
```

`path_id` is an optional input column. IDs are unsigned 32-bit integers; choose
distinct IDs for distinct paths to the same prefix. A missing or blank ID uses
zero when sending with ADD-PATH, or ordinary NLRI otherwise. An explicit ID
without negotiated send permission fails the file load rather than silently
collapsing paths. The dump adds a `path_id` column if local receive is
configured; cells are blank for ordinary NLRI and populated for identified
announcements and withdrawals. Input CSV is still an initial announcement list.

## End-of-RIB testing

For example, set `"endOfRib": {"ipv4DelaySeconds": 0, "ipv6DelaySeconds": 5}`
on the sender. After the last CSV batch has been written, the peer sends classic
IPv4 EOR immediately and IPv6 EOR five seconds after the same load boundary.
Set the IPv6 delay to `null` to withhold just that marker. IPv6 EOR requires
mutual `ipv6-unicast`; classic IPv4 EOR does not require an MP capability.
A header-only CSV is a successful empty load. A failed load does not trigger
automatic EOR. Disconnect cancels pending delays; reconnect starts a fresh replay.

Received markers are reported on stderr, not as route rows in `output`. The
wire markers have no path IDs even when ADD-PATH is active. **BgpConsole
supports sending and receiving End-of-RIB (EOR), but does not support Graceful
Restart (GR) or Long-Lived Graceful Restart (LLGR).** It does not advertise
either restart capability or retain stale routes as a helper. Use it to verify
replay and EOR ordering, not forwarding continuity during an outage.

[Previous: Send live commands](04-live-commands.md) | [Guide index](README.md)
