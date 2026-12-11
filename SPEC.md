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

The exact file syntax, CLI spelling, and batching strategy are implementation
decisions. Use public BGP specifications and original fixtures; no internal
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
Live commands to selectively announce or withdraw after the initial load,
additional address families, and ADD-PATH can follow without expanding this
first milestone.
