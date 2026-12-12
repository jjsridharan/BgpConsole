# 04. Send live commands

Start the sender with `--commands` in addition to `--config`.
The controller owns stdin and stdout; logs remain on stderr. No server port or
route table is added. A header-only CSV is valid if all routes will be dynamic.

1. Read one JSON object per stdout line. Wait for `{"event":"ready","peer":"router-a","session":"..."}` for the intended peer.
   This means the initial CSV writes completed **locally**, not that the peer
   installed the routes. Delayed or withheld EOR does not block this event.
2. Use that opaque session string in each stdin command. With the loopback
   peers from chapter 1, replace `SESSION` and enter one line at a time:

   ```jsonl
   {"id":"a1","session":"SESSION","op":"announce","prefix":"198.51.100.0/24","nextHop":"192.0.2.1","asPath":[64512],"origin":"igp"}
   {"id":"w1","session":"SESSION","op":"withdraw","prefix":"198.51.100.0/24"}
   ```

3. Read the result: `{"id":"a1","session":"SESSION","status":"written"}`.
   `written` means the frame write completed. Verify receipt at the receiver,
   for example with the receiver's `output` file. The command ID is for correlation, **not**
   deduplication. Repeating an announcement, even unchanged, sends it again.

```mermaid
sequenceDiagram
    participant C as Controller
    participant S as Sender
    participant R as Receiver
    S-->>C: ready (session ID)
    C->>S: announce (ID a1, session ID)
    S-)R: BGP UPDATE
    S-->>C: written (ID a1)
    Note over R: Verify the announce row in the receive dump
```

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

[Previous: Announce routes and verify receipt](03-routes-and-receipts.md) | [Guide index](README.md) | [Next: Negotiate optional features](05-protocol-options.md)
