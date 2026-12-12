# 01. Your first BGP session

You need the .NET 10 SDK and two terminals in the repository root. No external
router or administrator privileges are required.

```mermaid
flowchart LR
    I["routes.csv"] --> S["Sender: AS 64512"]
    S -->|"BGP over loopback"| R["Receiver: AS 64513 on port 42179"]
    R --> O["received.csv"]
```

**1. Start the receiver** in terminal 1. Wait for `Listening on 127.0.0.1:42179`.

```shell
dotnet run -c Release --project src/BgpConsole -- --config docs/examples/receiver/peers.json --output received.csv
```

**2. Start the sender** in terminal 2. It announces the two prefixes in
[routes.csv](examples/routes.csv) as soon as the session opens.

```shell
dotnet run -c Release --project src/BgpConsole -- --config docs/examples/peers.json --commands
```

**3. Withdraw one prefix.** In terminal 2, copy the `session` value from the
`ready` event, replace `SESSION` below, and paste the line into the running sender:

```json
{"id":"w1","session":"SESSION","op":"withdraw","prefix":"203.0.113.0/25"}
```

**4. Verify receipt.** `written` means the sender wrote the UPDATE, not that
the receiver saw it. Open `received.csv` in the repository root. Its `action`
and `prefix` columns should show these rows in order:

```text
announce  203.0.113.0/25
announce  203.0.113.128/25
withdraw  203.0.113.0/25
```

Press Ctrl+C in both terminals. For another run, choose a new `--output`
filename; BgpConsole does not overwrite existing dumps.

## Stopping and reconnecting

Use `--help` for syntax. Status and errors go to stderr. After the CSV ends,
the session stays connected. If the peer disconnects, BgpConsole can reconnect
and replay the CSV from row one. **Ctrl+C** shuts down the listener and active
connections. Exit codes: `0` for normal shutdown/help, `2` for invalid command
syntax, `1` for invalid config, file or startup failure. CSV syntax is validated
before peering; encoding still depends on the negotiated session capabilities.
See the [spec](../SPEC.md) for CSV syntax and benchmark criteria.

[Guide index](README.md) | [Next: Configure peers](02-peer-configuration.md)
