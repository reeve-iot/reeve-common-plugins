# Midea Air Conditioner internals

Configuration and usage are in the [plugin README](../../src/Reeve.Plugins.MideaAc/README.md).

## Connection model

Only the replica holding the connection-ownership lease on the configured address (`DeviceIp` as text) opens a socket
and polls. The unit accepts several connections at once, so two pollers would double its poll rate and drop its
Wi-Fi module off the network. See [plugin conventions](../architecture/plugin-conventions.md) for the lease model.

- A follower retries the acquire every 45 to 90 seconds.
- The leader checks the lease before every poll. A lost lease, or a probe that throws, closes the connection at once.
- The unit closes an idle socket, usually before the next default poll. When a read on a connection that has
  worked before fails, the plugin reconnects once and retries the read, keeping the lease. A second failure is a real
  failure.
- A real failure (the retry fails too, or the credentials cannot be obtained) reports the device unavailable once
  and releases the lease. The next published reading reports the device available again.
- Stop releases the lease, so a peer takes over on its next acquire. A worker that does not finish within 10 seconds
  is abandoned.

Each poll sends one state query. The capability query runs on every new connection, since a firmware update can add
functions; the descriptor is announced again only when the capability fingerprint changes.

## Protocol

Three layers, innermost first:

| Layer | Content |
|---|---|
| Application frame | Starts with `0xAA` and appliance type `0xAC`; a CRC8 over the payload and a checksum over the frame. |
| 5A5A packet | 40-byte header with the device id and a timestamp, the frame encrypted under the published protocol key, and a signature. |
| 8370 envelope | Carries every packet after the handshake, encrypted with the session key. Its SHA-256 signature covers header and plaintext, so it is checked after decryption. |

The handshake sends the token; the session key is decrypted from the reply with the key and checked against the
reply's signature, so a wrong pair cannot yield a plausible key. The unit reports a token that is not its own with an
error envelope (type `0x0F`) or a short reply; these, an undecryptable reply and a signature mismatch all count as a
rejected credential. The plugin waits 1 second after the handshake before the first request, because the unit
silently drops a write sent sooner.

Connect and response timeouts are 10 seconds each, the UDP discovery probe waits 5 seconds and cloud requests 20
seconds. Only one exchange runs at a time, because replies carry nothing to match them to requests. A complete
message already buffered when a request is sent arrived before it and is discarded, and a reply whose command id is
not the one the request expects (`0xC0` for a state query or a control command, `0xB5` for the capability query) is
skipped until the expected one arrives or the response timeout ends. A stale message with the expected command id
cannot be told apart from the real reply.
A corrupt or truncated message faults the connection, which is then rebuilt. The discovery probe accepts replies
only from the configured `DeviceIp`; a datagram from any other address is dropped and does not count against the
probe.

## State mapping

The state reply carries fields for energy, humidity, auxiliary heat and self-clean whether or not the hardware has
them, so support is read only from the capability reply, and a feature that is not reported is never shown as false
or zero. A temperature byte of `0xFF` means no reading.

- `fan_only` is always offered; the other modes come from the capability reply. Smart dry is shown as `dry`.
- Silent and max fan speeds are shown as `low` and `high`. Without a fan capability entry, `auto`, `low`, `medium`
  and `high` are offered.
- The unit has one four-valued swing field for both axes; each canonical swing key sets its own half.
- ECO, turbo and sleep are independent switches on the unit while the canonical preset holds one value, so ECO is the
  preset and turbo is a fan mode.
- The unit has no partial update. Every write restates the whole setpoint block, folded onto the last reading, so
  setting a temperature never changes the fan or the mode. Turning the unit off keeps every other field.
- The state the unit returns in answer to a write is published at once; there is no follow-up read.
- Each publish is a whole poll snapshot and names no reported keys.

## Commands

The plugin accepts typed canonical commands only. On the lease holder a command takes the same lock as the poll loop
and is sent on the open connection, which it may rebuild once after an idle close. It never opens a connection where
none is open, so it cannot leave a second socket beside the poll loop's.

On a follower a command goes straight to the holder through the host's connection-ownership service, keyed by the
device's lease id; the follower never takes the lease itself. The holder outcomes map to "NOT executed" or "may have
been executed" as described in [replicas](../operations/configuration.md#replicas). No outcome is retried by
the plugin, so a command that may have run is never sent twice.

## Credentials

The cloud client logs in to `mapp.appsmb.com` (login id, login, token fetch) and never retries. It asks for the
token list under both byte orders of the device id; each returned pair is checked by a handshake with the unit, and
the first pair the unit accepts is stored under `credentials/<device id>` as a sensitive object. The log names the
byte order that was accepted.

Fetching runs under a cluster-wide lease, `midea:cloud-credential`, because object storage is last-write-wins: a
replica that cannot take it waits 5 seconds and re-reads storage. The lease only keeps two replicas from fetching at
the same moment. After a failed renewal the worker waits 5 minutes before trying again.

The command body and packet signatures use a published protocol constant and give neither confidentiality nor
authenticity; only the per-device session key protects traffic. Secrets never appear in exceptions, logs or
`ToString`.
