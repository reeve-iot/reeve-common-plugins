# NUT UPS internals

Configuration, device fields and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.Nut/README.md).

## Connection model

Only one replica connects to `upsd` for an instance: the one holding that instance's connection-ownership lease on
`nut:<host>:<port>/<upsName>`, with `host` as written in the configuration. Two instances configured for the same
UPS each hold their own lease and both connect. The other replicas retry the acquire every 15 s plus up to 7.5 s of
jitter, which stays below the host's lease lifetime (30 s by default). On a single-replica host the plugin always
connects.

The leader probes the lease before every poll; a probe that throws counts as lost. Losing the lease closes the
socket and stops publishing without marking the device offline, since the new owner publishes it. Stop closes
the socket and releases the lease, so a follower takes over on its next retry, within about 22.5 s.

The connection is persistent. A dropped connection, a request timeout or a protocol violation closes it, marks
the device offline and reconnects with exponential backoff from 2 s. The backoff base is capped at 40 s and
up to 50 % jitter is added, so near the cap the delay is spread over 40–60 s and instances do not retry in
step. The lease is kept while reconnecting: rebuilding a socket is not a change of ownership.

## Protocol

The plugin sends `LIST UPS` once per connection and `LIST VAR <ups>` once per poll. That one round trip returns
every variable and is also how the plugin learns what the UPS supports, so nothing depends on one model's variable
set.

The UPS name is placed unquoted into `LIST VAR`, which is why whitespace, control characters, quotes and
backslashes are refused in the configuration rather than escaped.

Replies are read with hard caps: 4096 bytes per line, 1024 variables per reply and 5 s per request. Exceeding a
cap, a timeout or any I/O failure leaves the stream in an unknown state, so the connection is dropped and
rebuilt. Text from `upsd` is decoded as UTF-8 when it is valid UTF-8 and as Latin-1 otherwise,
so an 8-bit model name stays readable.

The host is validated, not normalised: it stays as written in the `sourceId` and the lease id, while the
socket dials the canonical form of an IP address.

## State mapping

For the power estimate, `ups.realpower.nominal` counts only when it is positive. With no power source
`nut.powerEstimated` has no value.

Each reading is stamped with the time it was received.

## Failure handling

| Event | Behaviour |
|---|---|
| `ERR UNKNOWN-UPS` during a poll | device offline, Degraded, reconnect |
| any other `ERR` | logged, retried on the next poll; the device stays online with its last values, and health turns Degraded after 3 poll intervals without a good reading |
| the host refuses a publish | retried on the next poll, logged as a warning once per streak; the socket stays open and the device is not marked offline; health turns Degraded after 3 poll intervals |

The device is marked offline once per outage, also from a replica that never announced it, so a new leader
that cannot reach `upsd` does not leave the device online with frozen values. It comes back online with the
first good reading after an outage or after this replica takes the lease.

