# BgpConsole

Run one or more BGP peers and advertise IPv4/IPv6 route CSVs. With the .NET 10 SDK, from
the repository root:

```shell
dotnet run -c Release --project src/BgpConsole -- --config examples/peers.json
```

## How does it compare with ExaBGP?

In a cold-start test, one generator process on one VM emulated 96 peers.
Each peer announced 10,000 IPv4 and 10,000 IPv6 host routes to the same
router under test. Each route was reflected to one partner. Every passing run
verified all 1.92 million input announcements at the router and all 1.92 million
reflected deliveries at the receivers, including their expected route attributes.

| Time in seconds | BgpConsole (4 runs, min-max) | ExaBGP 5.0.15 (1 run) |
|---|---:|---:|
| Launch to first TCP SYN | 3.27-3.46 | 520.50 |
| Launch to first route at router NIC | 3.33-3.50 | 520.70 |
| Launch to last route at router NIC | 7.06-7.42 | 588.32 |
| Launch to last reflected route recorded | 50.99-52.50 | 594.82 |
| First TCP SYN to last reflected route recorded | 47.72-49.07 | 74.32 |

Most of the difference was **before the first connection attempt**. The launch
clock includes loading per-peer CSVs for BgpConsole or static neighbor routes
for ExaBGP. After the first SYN, the clock still includes session establishment,
route reflection, and recording the results (per-prefix CSV for BgpConsole;
a separate per-UPDATE JSON observer for ExaBGP). Neither measure is isolated
encoder throughput or time to forwarding-table installation.

In an earlier trial on a different router build, BgpConsole reached the full
96-peer input count twice but had session resets before receiver verification
completed. The cause was not established. The four passes above used disk-backed
output without rebooting the generator between runs; they are not a capacity guarantee.

## Configure peers

The [sample config](examples/peers.json) uses loopback and unprivileged ports.
Start a peer listening on `127.0.0.1:42179` in AS 64513, expecting AS 64512.
BgpConsole listens on port 1179 and also dials the peer unless `passive` is
true. With a remote router, use the actual peer and local bind addresses.
The [sample routes](examples/routes.csv) are announced as supplied: no implicit
AS prepend or next-hop rewrite.

Use one JSON array even for a single peer. To migrate an old config, wrap its
peer object in `[]`, give it a unique `name`, and move `--routes` and optional
`--output` into its `routes` and `output` properties. Paths in each entry are
relative to **peers.json**, not the process working directory. The host parses
each distinct normalized absolute CSV path once at startup and keeps the parsed
rows in memory. Peers sharing a file replay it independently; editing the file
has no effect until restart. Memory scales with the total distinct input.

For emulated routers connecting to one DUT, use distinct assigned `localAddress`
values and router IDs. No network namespaces or address aliases are created by
the application. Peers using the same local address and port share one TCP
listener and must have distinct remote IPs for inbound dispatch.

To observe what a peer actually sends, set `"output": "received.csv"` on the
receiver's peer entry. For a one-entry config without `output`, the CLI also
accepts `--output <file>` relative to the working directory. Choose a distinct
new filename per peer; existing files are never overwritten.
The UTF-8 CSV contains `peer,action,prefix,next_hop,as_path,origin,attributes_hex`,
an optional `path_id`, then `local_pref,communities`. Absent attributes have empty cells.
Each received IPv4 or negotiated IPv6 prefix gets its own row, including repeated announcements
and withdrawals. Withdrawals leave the attribute columns empty. `attributes_hex`
lists `flags:type:value` in hex for each attribute; AS sets use braces in the
readable `as_path`. An empty End-of-RIB marker has no prefix and produces no row.
The dump stays open across reconnects and is flushed after each UPDATE. Slow
disk writes backpressure the receiver instead of dropping rows. Omit `output`
to skip dump decoding, formatting, and file writes.

| JSON key | Meaning |
|---|---|
| `name`, `routes`, `output` | Unique name and route CSV path (required); receive dump path (optional). |
| `localAddress`, `peerAddress` | Required transport IP literals of the same family. IPv6 routes can be exchanged over IPv4 TCP, and vice versa. |
| `localAs`, `peerAs` | Required local and expected remote two-octet AS numbers (1-65535). |
| `routerId` | Required nonzero, dotted-decimal BGP identifier. |
| `listenPort`, `peerPort` | Default 179. Local port 0 lets the OS allocate a port. |
| `holdTimeSeconds` | Default 90. Zero disables hold and keepalive timers; otherwise at least 3. |
| `passive` | Default false. True accepts inbound TCP only, including after a disconnect. |
| `capabilities` | Optional array: `ipv4-unicast`, `ipv6-unicast`, `extended-next-hop`. Default `[]`. `extended-next-hop` requires `ipv4-unicast`. Four-octet AS and arbitrary capability codes are not supported. |
| `addPath` | Optional object, e.g. `{"ipv4":"both","ipv6":"receive"}`. Each direction is `none` (default), `send`, `receive`, or `both`. IPv6 requires `ipv6-unicast`. |
| `endOfRib` | Optional object. For each family, a missing or `null` delay withholds its automatic marker, `0` sends immediately after the initial load, and a positive number delays it by that many seconds. |

### LOCAL_PREF and standard communities

CSV announcements can append any of `path_id`, `local_pref`, and `communities`
in any order after the four required columns. For example:

```csv
prefix,next_hop,as_path,origin,local_pref,communities
198.51.100.0/24,192.0.2.1,64512,igp,200,64512:42 64512:43
```

`LOCAL_PREF` is **well-known discretionary**, but must accompany route
announcements on iBGP sessions. When the local and peer AS match, BgpConsole
sends the unsigned 32-bit override or defaults to 100. On ordinary eBGP it
omits LOCAL_PREF even if specified. `COMMUNITIES` is **optional transitive**:
each `high:low` pair contains two decimal 16-bit integers. Omit or leave the
field empty to send no communities. Live `announce` accepts the same attributes
as `"localPref":200,"communities":["64512:42","64512:43"]`. Do not supply
either on `withdraw`. Extended and large communities are not supported.

### Live announce and withdraw

Start the sender with `--commands` in addition to `--config`.
The controller owns stdin and stdout; logs remain on stderr. No server port or
route table is added. A header-only CSV is valid if all routes will be dynamic.

1. Read one JSON object per stdout line. Wait for `{"event":"ready","peer":"router-a","session":"..."}` for the intended peer.
   This means the initial CSV writes completed **locally**, not that the peer
   installed the routes. Delayed or withheld EOR does not block this event.
2. Use that opaque session string in each stdin command. For example (replace
   `SESSION`; these examples assume IPv4 ADD-PATH send is negotiated):

   ```jsonl
   {"id":"a1","session":"SESSION","op":"announce","prefix":"198.51.100.0/24","nextHop":"192.0.2.1","asPath":[64512],"origin":"igp","pathId":100}
   {"id":"w1","session":"SESSION","op":"withdraw","prefix":"198.51.100.0/24","pathId":100}
   ```

3. Read the result: `{"id":"a1","session":"SESSION","status":"written"}`.
   `written` means the frame write completed. Verify receipt at the receiver,
   for example with the receiver's `output` file. The command ID is for correlation, **not**
   deduplication. Repeating an announcement, even unchanged, sends it again.

IPv6 uses the same syntax with IPv6 prefixes and next hops. IPv4 with an IPv6
next hop requires negotiated extended-next-hop permission. Supply all three
announcement attributes (`nextHop`, `asPath`, `origin`); omit them for
withdrawals. Supply `pathId` only when ADD-PATH send is negotiated for the
prefix family; in that case it is mandatory, including for withdrawals.

Commands are processed in order. Errors such as `invalid_prefix`,
`invalid_command`, `path_id_required`, `path_id_not_negotiated`,
`family_not_negotiated`, and `update_too_large` do not reset a healthy session.
Input is limited to 65,536 characters per line; a line without a usable ID
returns a null correlation ID. Before readiness commands return `not_ready`.
After reconnect, wait for a new `ready`; a previous session ID returns
`stale_session` once a replacement is ready. `delivery_unknown` means a write
could not be confirmed; commands are never rerouted or retried on another
session. Only the CSV replays. Closing stdin ends command input, not BGP.

### End-of-RIB testing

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

### Multiple paths to the same prefix (RFC 7911)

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

`path_id` is an optional input column. IDs are unsigned 32-bit integers; choose
distinct IDs for distinct paths to the same prefix. A missing or blank ID uses
zero when sending with ADD-PATH, or ordinary NLRI otherwise. An explicit ID
without negotiated send permission fails the file load rather than silently
collapsing paths. The dump adds a `path_id` column if local receive is
configured; cells are blank for ordinary NLRI and populated for identified
announcements and withdrawals. Input CSV is still an initial announcement list.

### IPv6 unicast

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

### IPv4 prefixes with IPv6 next hops

For bidirectional exchange, set `"capabilities": ["ipv4-unicast", "extended-next-hop"]`
on both peers. A row such as `198.51.100.0/24,2001:db8::1,64512,igp` now sends
IPv4 NLRI (AFI 1, SAFI 1) inside MP_REACH with a 16-byte IPv6 next hop. The
TCP transport may be IPv4 or IPv6; native `ipv6-unicast` is not required.
MP IPv4 must be mutual. Extended Next Hop is **directional**: the receiver
must advertise capability 5 with tuple `(1, 1, 2)`. If the peer does not,
the sender skips those batches rather than silently changing the next hop.
Classic IPv4 rows still use NEXT_HOP and the trailing NLRI. IPv4 MP_UNREACH
withdrawals have no next hop and need only the negotiated MP IPv4 family.

Use `--help` for syntax. Status and errors go to stderr. After the CSV ends,
the session stays connected. If the peer disconnects, BgpConsole can reconnect
and replay the CSV from row one. **Ctrl+C** shuts down the listener and active
connections. Exit codes: `0` for normal shutdown/help, `2` for invalid command
syntax, `1` for invalid config, file or startup failure. CSV syntax is validated
before peering; encoding still depends on the negotiated session capabilities.
See the [spec](SPEC.md) for CSV syntax and benchmark criteria.
