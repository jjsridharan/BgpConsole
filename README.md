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
AS prepend or next-hop rewrite. CLI paths are relative to the working directory.

To observe what a peer actually sends, add `--output received.csv` **on the
receiver**. Choose a new filename; existing files are never overwritten.
The UTF-8 CSV contains `peer,action,prefix,next_hop,as_path,origin,attributes_hex`.
Each received IPv4 prefix gets its own row, including repeated announcements
and withdrawals. Withdrawals leave the attribute columns empty. `attributes_hex`
lists `flags:type:value` in hex for each attribute; AS sets use braces in the
readable `as_path`. An empty End-of-RIB marker has no prefix and produces no row.
The dump stays open across reconnects and is flushed after each UPDATE. Slow
disk writes backpressure the receiver instead of dropping rows. Omit `--output`
to skip dump decoding, formatting, and file writes.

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
