# BgpConsole

Run one BGP peer and advertise an IPv4 route CSV. With the .NET 10 SDK, from
the repository root:

```shell
dotnet run -c Release --project src/BgpConsole -- --config examples/peer.json --routes examples/routes.csv
```

The [sample config](examples/peer.json) uses loopback and unprivileged ports.
Start a peer listening on `127.0.0.1:2179` in AS 64513, expecting AS 64512.
BgpConsole listens on port 1179 and also dials the peer unless `passive` is
true. With a remote router, use the actual peer and local bind addresses.
The [sample routes](examples/routes.csv) are announced as supplied: no implicit
AS prepend or next-hop rewrite. Both CLI paths are relative to the working directory.

| JSON key | Meaning |
|---|---|
| `localAddress`, `peerAddress` | Required IP literals of the same family. The CSV describes IPv4 routes even when TCP uses IPv6. |
| `localAs`, `peerAs` | Required local and expected remote two-octet AS numbers (1-65535). |
| `routerId` | Required nonzero, dotted-decimal BGP identifier. |
| `listenPort`, `peerPort` | Default 179. Local port 0 lets the OS allocate a port. |
| `holdTimeSeconds` | Default 90. Zero disables hold and keepalive timers; otherwise at least 3. |
| `passive` | Default false. True accepts inbound TCP only, including after a disconnect. |
| `capabilities` | Optional array. `[]` sends no optional capabilities; `["ipv4-unicast"]` advertises the IPv4/unicast multiprotocol capability. CSV announcements use classic IPv4 NLRI. ADD-PATH, four-octet AS and arbitrary capability codes are not supported. |

Use `--help` for syntax. Status and errors go to stderr. After the CSV ends,
the session stays connected. If the peer disconnects, BgpConsole can reconnect
and replay the CSV from row one. **Ctrl+C** shuts down the listener and active
connections. Exit codes: `0` for normal shutdown/help, `2` for invalid command
syntax, `1` for invalid config, file or startup failure. CSV rows are validated
during transmission: a later error stops the process but does not undo prior
advertisements. See the [spec](SPEC.md) for CSV syntax and benchmark criteria.
