# ESPHome internals

Configuration, devices and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.ESPHome/README.md).

## Connection model

Discovery runs on every replica: static hosts at start, then an mDNS scan every `MdnsScanIntervalMinutes`
(a Resync runs one scan on the replica that received it). Before dialling a node, a replica takes the
connection-ownership lease on the node id, so one replica holds each node's native API connection. A
replica that does not get the lease retries every 10 to 15 seconds until it does; while a node waits,
rediscovery only refreshes its address.

The holder probes its lease every 30 seconds. A lost lease, or a probe that throws, closes the connection
without marking any device unavailable, because the new holder publishes the node, and the replica goes
back to retrying the lease. A node that mDNS reports at a new host or port is closed, its lease released
and the node dialled at the new address.

A command for a node this replica does not hold goes to the backend's holder call, which runs it on the
lease holder; the outcome mapping is shared by all plugins and described in
[replicas](../operations/configuration.md#replicas). The command path only reads this replica's
connection table; it never takes or releases a lease, and nothing is retried.

A Redescribe for a node this replica does not hold, or whose entity listing is not finished, answers `NotOwner`.
On a ready holder it re-lists the node's entities (30 s timeout) and returns the new device model without
re-announcing devices or interrupting state and commands; a timeout keeps the old list.

The switch channel map (`channels/<node>`), API encryption keys (`api-key/<node id, lower-cased>`) and BLE
bindkeys (`bindkey/<MAC, upper-cased>`) live in the plugin's object storage, with characters outside a storage
segment replaced by `_` (`bindkey/AA_BB_CC_DD_EE_FF`). The two key views list these normalised forms.
Channel numbers are append-only (see [plugin conventions](../architecture/plugin-conventions.md)).

## Protocol

Each node connection sends `HelloRequest` (API 1.10, client info `Reeve Native Plugin`). A node below API
1.15 then gets the older `AuthenticationRequest` step with an empty password; a node that answers it with
`invalid_password` is marked *Auth failed*. Then come `DeviceInfoRequest`, a BLE advertisement
subscription for raw advertisements (flags `1`) when `bluetooth_proxy_feature_flags` has the raw advertisements
feature (`0x20`), `ListEntitiesRequest` and, once the listing is done, `SubscribeStatesRequest`. A proxy without
that feature (ESPHome before 2023.6) is not subscribed and logs a warning; the per-device advertisement message is
not decoded.

- The client pings every 15 seconds and drops a connection that has received nothing for 60 seconds. A
  watchdog checks every 60 seconds and drops a connection that has not finished its entity listing.
- Reconnect backoff starts at 1 s and doubles up to 60 s. It resets after a connection has framed a message, and
  every ended connection waits at least 1 s. A key change skips the wait.
- Plaintext frames are `0x00`, a varint length, a varint type and the payload. A varint past 32 bits, a
  length over 65535 bytes or an unknown preamble closes the connection: the framing has no
  resynchronisation marker. A plaintext preamble of `0x01` is not a framing error; it marks the node
  encrypted-only.
- State messages carry only the entity's protobuf key, so the plugin keeps a key-to-entity registry per
  connection.
- Each reading is stamped with its receipt time. Nothing on the wire carries a timestamp, and only the
  lease holder hears the node.
- A message names the keys it actually carried (`CanonicalDevice.ReportedKeys`), so a delta meter is billed
  only for values the node reported. On the native path these are the entity's numeric keys; the first
  state of each entity per connection (the dump a node sends on subscribe) names none. On the BLE path they
  are the keys of the freshly decoded advertisement, not of the accumulated snapshot.

### State mapping

- Brightness, cover position and tilt are 0–1 floats on the wire and percent in Reeve; commands are scaled
  back. Colour temperature is mireds on the wire and kelvin in Reeve.
- A sensor's state key is its device class, so names and units line up with other producers.
- Thermostat temperatures, setpoints and setpoint bounds are converted from the entity's
  `temperature_unit`, and setpoint commands back to it. Current temperature and two-point targets are read
  from `feature_flags`, or from the older boolean fields when the flags are zero. The vendor `off` mode
  maps to canonical `system_off`.
- A cover reports opening or closing while it moves, otherwise open or closed by position. Open and close
  are sent as position 1 and 0.
- A fan's percentage is `level × 100 / speed_count`, and a percentage command goes out as the nearest level.
- NaN floats, and sensor states flagged missing, become null.
- The plain switch-channel command (`switch.channels[n].isOn` on `<node>/#switches`) needs a boolean or
  `ON`/`OFF` value; anything else is refused rather than read as off.
- After a connect the switch device is held back until every switch has reported, or until a switch
  reports again after the first 3 seconds of the connection.

## API encryption

The encrypted transport follows ESPHome's Noise frame helper.

- Protocol `Noise_NNpsk0_25519_ChaChaPoly_SHA256`, the client as initiator, the node's 32-byte key as the
  PSK, prologue `NoiseAPIInit\0\0`.
- Every frame is `0x01`, a two-byte big-endian length, then the body. The client sends an empty hello frame
  and `0x00` plus the first handshake message in one write. The node answers with a hello (protocol `0x01`,
  the node name and, on newer firmware, its MAC, each NUL-terminated), then `0x00` plus its handshake
  message or `0x01` plus a reason. `Handshake MAC failure` means the key is wrong (*Encryption key
  rejected*); a `0x00` preamble means the node has no encryption configured (*Encryption not enabled on
  node*), and the client does not fall back to plaintext.
- A handshake frame over 512 bytes, or a handshake not finished within 30 seconds, ends the attempt.
- After the handshake each message is encrypted as a two-byte type, a two-byte length and the payload. A
  frame that fails authentication, is shorter than four bytes or declares a length past its data resets
  the connection.
- When the node id is a MAC and the hello carries a MAC that differs (ignoring case and separators), the
  session is refused before any API message (*A different node answers at this address*). A hello without
  a MAC is not checked.

The transport is chosen before every connection attempt from three facts: a key is stored, the latest mDNS
record carries `api_encryption`, and the node answered a plaintext hello with `0x01`.

| Facts | Transport |
|---|---|
| A key is stored | Noise |
| No key, and either of the other two | Not dialled: *Encryption key required* |
| None | Plaintext |

The mDNS fact is cleared by a later record without `api_encryption`, the learned one by removing the key, and both
by a framed plaintext session or a plaintext answer to the Noise hello. A key lookup has three outcomes: a key, no
key, or unknown. Unknown (a failed read with no key read before, or a stored value that is not 32 bytes) refuses the
dial with *Encryption key unavailable*, so a storage outage also holds back nodes that would connect in plaintext. A
key read before is used while storage is down.

Setting or removing a key closes the live connection, or cancels a dial or handshake in progress, on the
replica that served the action. Other replicas keep their cached key until their next successful read, so
during a storage outage they may still use a key removed elsewhere, only ever for an encrypted connection.

A forged mDNS record with `api_encryption` keeps a keyless plaintext node offline while the forger keeps
answering; the plugin does not try to detect it.

## BLE advertisements

The subscription rides the node's authenticated API connection, so it shares the node's lease: no second
socket and no separate election. Both advertisement messages are parsed, the older per-device message
(id 67) and the raw batched one, since the firmware decides which it sends.

- Only advertisements carrying MiBeacon (`0xFE95`) or BTHome (`0xFCD2`) service data are mapped and parsed;
  the rest are dropped. A new decoder needs its UUID added to `EspHomeAdvertisementMapper`, or its
  advertisements are dropped unread.
- An advertisement that fails to decode is dropped alone and counted; it never resets the node's
  connection, and a raw batch keeps the advertisements around the bad one.
- A MAC enters the sensor table only from a frame that decoded a capability. The table, the bindkey cache
  and each sensor's rotating-telemetry accumulator are in memory per plugin instance on one replica: they
  survive a reconnect on that replica, while a replica that takes the node over starts from its own table.
  A re-announcement keeps every capability slot announced before, because the first frame back may carry
  only one reading.
- The bindkey cache is loaded from storage at start and on every node connect, and a dash- or space-separated
  address is refused.

## Failure handling

- Stopping cancels the discovery loop, the lease retries and every connection, then releases the leases.
- When a connection drops, every device of the node (entities, switch device and relayed BLE sensors) is
  reported unavailable, unless the node declares deep sleep. A report still running when the node
  reconnects stops, and states are subscribed only after it ends. Giving a connection up on lease loss or
  on Stop reports nothing. A node that is already unreachable when the plugin starts keeps the
  availability the host last stored.

## Metrics

Meter `Reeve.Plugins.ESPHome`, tagged with `instance_id`:

| Metric | Type | Labels |
|---|---|---|
| `reeve_esphome_connections` | Gauge | `state`: `connected`, `auth_failed`, `encryption_key_required`, `encryption_key_rejected`, `disconnected` |
| `reeve_esphome_messages_total` | Counter | `direction` (`in`, `out`), `type` (message name) |
| `reeve_esphome_ble_decode_failures_total` | Counter | none |
