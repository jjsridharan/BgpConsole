# 02. Configure peers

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

```mermaid
flowchart LR
    F["routes.csv"] -->|"Parse once"| S["Shared route snapshot"]
    S --> A["Peer A replay"]
    S --> B["Peer B replay"]
    A -->|"Session A"| RA["Router A"]
    B -->|"Session B"| RB["Router B"]
```

If session A reconnects, only peer A restarts its replay.

For emulated routers connecting to one DUT, use distinct assigned `localAddress`
values and router IDs. No network namespaces or address aliases are created by
the application. Peers using the same local address and port share one TCP
listener and must have distinct remote IPs for inbound dispatch.

## Peer settings

Keys are case-sensitive. Unknown and duplicate keys are rejected. Compare the
[sender](examples/peers.json) and [receiver](examples/receiver/peers.json):

| Key | Required or default | What it controls |
|---|---|---|
| `name` | Required | Unique peer label. The sender's `ready` event names `router-a`; use its session ID for live commands. |
| `routes` | Required | CSV to announce when a session opens. The sender uses `routes.csv`; the receiver uses a header-only `empty.csv` to announce nothing. |
| `output` | Omitted: no dump | New CSV file for updates **received** by this peer. Use a distinct path per peer. |
| `localAddress` | Required | IP literal to bind on this host. Both examples use loopback (`127.0.0.1`). |
| `peerAddress` | Required | Remote IP literal, not a DNS name or wildcard. Must match the family of `localAddress`, not necessarily the family of the advertised routes. |
| `listenPort` | `179` | Local TCP listener, `0`-`65535`; `0` asks the OS for a free port. The receiver listens on `42179`. |
| `peerPort` | `179` | Remote TCP port, `1`-`65535`. The sender dials `42179`, **the receiver's listen port**, not its own `1179`. |
| `localAs` | Required | AS number offered in OPEN (`1`-`65535`). The sender offers `64512`. |
| `peerAs` | Required | AS number expected in the remote OPEN. The sender expects `64513`; the receiver reverses the pair. Same AS means iBGP. |
| `routerId` | Required | Nonzero IPv4-format BGP identifier, independent of the transport address. These peers use `192.0.2.1` and `192.0.2.2`. |
| `holdTimeSeconds` | `90` | Proposed hold time: `0` or `3`-`65535` seconds. The smaller of the two offers wins; zero disables hold and keepalive timers. |
| `passive` | `false` | `false` allows dialing and accepting connections. `true` only accepts: the receiver waits for the sender. |
| `capabilities` | `[]` | Empty supports classic IPv4. `ipv4-unicast` offers multiprotocol IPv4; `ipv6-unicast` offers IPv6. `extended-next-hop` offers IPv4 routes with an IPv6 next hop and requires `ipv4-unicast`. No duplicates. |
| `addPath.ipv4`, `addPath.ipv6` | `"none"` each | For each family: `send` advertises multiple paths, `receive` accepts them, `both` does both, `none` does neither. Requires a complementary peer direction; IPv6 also needs `ipv6-unicast`. |
| `endOfRib.ipv4DelaySeconds`, `endOfRib.ipv6DelaySeconds` | `null` each | Omit or set `null` to withhold the family's end marker. `0` sends it after initial replay; `1`-`4294967` delays it by that many seconds. IPv6 must be negotiated. |

[Previous: Your first BGP session](01-first-session.md) | [Guide index](README.md) | [Next: Announce routes and verify receipt](03-routes-and-receipts.md)
