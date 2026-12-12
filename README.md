# BgpConsole

Run one or more BGP test peers from one .NET process. Announce IPv4 and IPv6
routes from CSV, send live announcements and withdrawals, and record what the
other peer actually receives.

**[Start here: your first BGP session](docs/01-first-session.md).**
Run two peers on loopback with the .NET 10 SDK. No router or admin access needed.

## User guide

| Chapter | Topics |
|---|---|
| [01. Your first BGP session](docs/01-first-session.md) | Start two loopback peers, verify announcements and a withdrawal, stop and reconnect. |
| [02. Configure peers](docs/02-peer-configuration.md) | Peer identity, addresses, ports, AS numbers, hold timers, passive mode, file paths and multi-peer setup. |
| [03. Routes and receipts](docs/03-routes-and-receipts.md) | Route CSV fields, `LOCAL_PREF`, standard communities and the receive dump. |
| [04. Live commands](docs/04-live-commands.md) | Readiness, session IDs, JSON announcements and withdrawals, acknowledgments and errors. |
| [05. Optional protocol features](docs/05-protocol-options.md) | IPv6 unicast, IPv4 with IPv6 next hops, ADD-PATH and End-of-RIB. |

[Runnable examples](docs/examples/) · [Protocol specification](SPEC.md)

## How does it compare with ExaBGP?

One generator process on one VM emulated 96 peers, each announcing 10,000 IPv4
and 10,000 IPv6 host routes. Each passing run verified 1.92 million inputs at
the router and 1.92 million reflected deliveries at the receivers.

| Time in seconds | BgpConsole (4 runs, min-max) | ExaBGP 5.0.15 (1 run) |
|---|---:|---:|
| Launch to first TCP SYN | 3.27-3.46 | 520.50 |
| Launch to first route at router NIC | 3.33-3.50 | 520.70 |
| Launch to last route at router NIC | 7.06-7.42 | 588.32 |
| Launch to last reflected route recorded | 50.99-52.50 | 594.82 |
| First TCP SYN to last reflected route recorded | 47.72-49.07 | 74.32 |

Most of the difference was before the first connection attempt. Launch times
include loading CSVs or ExaBGP static routes. Post-SYN times still include
session establishment, reflection and receiver observation (per-prefix CSV vs.
a per-UPDATE JSON observer), not just encoding.

Two earlier BgpConsole attempts on a different router build reached the full
input count but had session resets before receiver verification finished.
The cause was not established. The four passes above used disk-backed output
without rebooting the generator between runs; they are not a capacity guarantee.
