# BgpConsole: initial specification

BgpConsole is an open-source .NET command-line application for exercising a
BGP peer. Give it a neighbor and a route file: it establishes a real session
and advertises the file's routes as quickly as the peer can accept them. An
optional output file records what the neighbor advertises back.

## First release

1. **Establish one session.** Configure the neighbor address, local and expected
   remote AS numbers, local BGP identifier, and capabilities to offer. Use a
   small BGP finite-state machine for connection setup, OPEN and KEEPALIVE
   exchange, hold-time expiry, and session teardown. Send route UPDATEs only
   in Established state. Support inbound as well as outbound TCP connections;
   by default the peer both listens and dials. An optional per-peer `Passive`
   setting disables outbound TCP attempts, including retries after disconnect.
   Inbound sessions still exchange OPENs, KEEPALIVEs, and routes normally.
   The session layer resolves simultaneous connections after OPEN exchange,
   not in the TCP listener. Start with IPv4 unicast. Reject unsupported
   configuration explicitly; offering a capability does not mean the neighbor
   negotiated it.
2. **Advertise the input file.** Accept a file of initial announcements, each
   identifying a prefix and its path attributes. File preparation and session
   setup may overlap: sending can start as soon as the session is established
   and a batch is ready. Preserve the advertised prefixes and attributes when
   batching. Report malformed input or a session loss during transmission as
   an incomplete load, not a successful one.
3. **Optionally dump received routes.** Accept an output path as a command-line
   argument. Record received announcements (prefix and attributes) and
   withdrawals in receive order, including repeated changes to a prefix. This
   is an event log, not a snapshot of best routes. Without an output path,
   skip dump formatting and disk writes. Surface output failures rather than
   silently losing records.

## Initial route CSV

Use UTF-8, the four leading columns below, and one announcement per subsequent line:

```csv
prefix,next_hop,as_path,origin
203.0.113.0/25,192.0.2.1,64512 64496,igp
203.0.113.128/25,192.0.2.1,64512 64496,igp
198.51.100.0/24,192.0.2.2,64513,igp
```

IPv4 uses four dotted-decimal octets without leading zeros. IPv4 routes may
use IPv6 next hops under RFC 8950 when both OPENs advertise MP IPv4 unicast
and the receiving speaker advertises the IPv4/unicast/IPv6 capability tuple.
Native IPv6 rows
use an IPv6 CIDR and IPv6 next hop; their MP-BGP family must be negotiated by
both OPENs before transmission. IPv4 and IPv6 rows may share a file.
Prefixes must have no
host bits set. `as_path` is a space-separated sequence of ASNs (1-65535),
leftmost first; an empty field means an empty path. No AS is added implicitly.
`origin` is `igp`, `egp`, or `incomplete`. Surrounding whitespace and optional
double quotes around a field are allowed. Embedded commas, quotes, multiline
fields, comments, and blank records are not supported. Header-only files are
valid. The reader streams in order, preserves duplicates, and stops on the
first invalid record with the file, physical row, and column in the error.

The optional columns `path_id`, `local_pref`, and `communities` may follow in
any order. `local_pref` is a uint32; iBGP announcements default to 100 and
ordinary eBGP omits it. Standard communities are space-separated `high:low`
pairs of uint16 values; an empty field omits the attribute.
The `path_id` column distinguishes multiple paths for one
IPv4 or IPv6 unicast prefix. Announcements and withdrawals carry a four-byte
ID only in the direction negotiated via RFC 7911 (see the README for examples).

The CLI accepts one `peers.json` array, with one or more named peer entries.
Each specifies its own route path. The host resolves paths relative to this
file, parses each distinct CSV once before peering, and retains the snapshot
until shutdown. Each established session replays its own cursor from row one
and encodes for its own negotiated capabilities. Consecutive rows with identical origin, ordered AS path,
next hop, communities and effective local preference share a frame up to the 4096-byte limit. End of file flushes the
last batch without disconnecting the peer. By default neither family sends
End-of-RIB. Optional per-family delays schedule one marker after successful
load completion on that session; omitting a family withholds its marker.
An error partway through a load cannot retract frames already sent.

After successful initial replay, opt-in JSON Lines commands on stdin can
announce a complete route or withdraw a specific prefix/path ID on the named
session. No advertised-route table, deduplication, or replay of live commands.
The [CLI protocol](README.md#live-announce-and-withdraw) describes readiness
and errors; neither readiness nor a successful local write proves peer receipt.
Use public BGP specifications and original fixtures; no internal
libraries, source, or lab configuration are prerequisites.

## How we will judge it

For session management, force two simultaneous TCP connections to the same
peer. Before confirmation, retain the connection initiated by the speaker
with the higher BGP identifier (higher AS breaks an external-peering tie).
A duplicate must not displace an established session. Disconnect the winner
and verify a replacement can establish. Use the smaller advertised hold time;
zero disables both hold expiry and periodic KEEPALIVEs. These checks do not
require route selection or an UPDATE encoder.

Expose inbound and outbound progress separately: Idle (inactive), Connect
(outbound TCP attempt), Active (listening or waiting to retry), OpenSent
(local OPEN written), OpenConfirm (peer OPEN accepted; awaiting confirmation),
and Established. Passive mode leaves outbound progress Idle. A losing
candidate must not change the surviving connection's phase.

- **Correctness first:** establish a session with an independent BGP speaker.
  Verify that it receives the expected prefixes and attributes from the input
  file. Have it announce, change, then withdraw a different prefix and verify
  all three events in the output file, in order.
- **Speed is a goal, not a claim:** compare against ExaBGP in the lab using the
  same machine resources, receiver, route set, capabilities, and preload rules.
  Report both process start to last correct route at the receiver and session
  establishment to that same event. The first includes preparation; the second
  shows how quickly an established peer is fed. Report route count, elapsed
  time, and routes per second. Measure send-only and send-with-dump separately.

## Not in the first release

No best-path selection, route reflection, or forwarding-table installation.
Address families beyond IPv4/IPv6 unicast remain outside this milestone.
