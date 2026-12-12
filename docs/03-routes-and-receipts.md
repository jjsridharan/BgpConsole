# 03. Announce routes and verify receipt

## Route CSV

Read the sender's first row as: **announce `203.0.113.0/25` via `192.0.2.1`,
with AS path `64512` and origin `igp`.** The next hop is a route attribute,
not the loopback address that carries the TCP connection.

| Column | Meaning |
|---|---|
| `prefix` | Destination network in CIDR notation, with host bits clear. |
| `next_hop` | IP address advertised as the next hop for that network. |
| `as_path` | Ordered, space-separated AS numbers. Sent as supplied, without prepending `localAs`. |
| `origin` | BGP origin attribute: `igp`, `egp`, or `incomplete`. |
| `path_id` | Optional unsigned 32-bit identifier for one path to a prefix; see [ADD-PATH](05-protocol-options.md#multiple-paths-to-the-same-prefix-rfc-7911). |
| `local_pref` | Optional unsigned 32-bit preference for iBGP; higher is preferred. |
| `communities` | Optional space-separated standard community tags, e.g. `64512:42`. |

## LOCAL_PREF and standard communities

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

## Receive dump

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

[Previous: Configure peers](02-peer-configuration.md) | [Guide index](README.md) | [Next: Send live commands](04-live-commands.md)
