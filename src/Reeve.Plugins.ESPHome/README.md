# ESPHome

Connects Reeve to [ESPHome](https://esphome.io) nodes over the ESPHome native API. Nodes are found
with mDNS or listed by hand, and their entities appear as Reeve devices that report state and take
commands. A node that runs as a Bluetooth proxy also relays nearby BLE sensors (Xiaomi MiBeacon and
BTHome), which the plugin decodes into sensor devices.

One instance can serve every ESPHome node on the network.

## Requirements

- A Reeve host with Reeve SDK 1.13.0 support.
- ESPHome nodes with the `api:` component enabled, reachable from the Reeve backend on TCP port 6053
  (or the port the node advertises).
- For automatic discovery, mDNS (`_esphomelib._tcp`) must reach the backend. When the backend runs in a
  container whose multicast stays on the bridge, or a node sits on another subnet or VLAN, list the node
  under `StaticHosts`.
- Nodes protected with an API password are not supported; use API encryption instead.

## Installation

Install **ESPHome** from the plugin marketplace in Reeve, where the official index lists it, then add an
instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/esphome`.

When the UniFi plugin reports a network client whose MAC starts with `18:FE:34` (one Espressif prefix), Reeve
suggests this plugin for it.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `MdnsEnabled` | Boolean | yes | `true` | Discover nodes with mDNS |
| `MdnsScanIntervalMinutes` | Integer | yes | `5` | Minutes between mDNS scans. Use 1 or more. A non-integer value means 5. |
| `StaticHosts` | Large text | no | empty | Nodes to connect to directly, one `host` or `host:port` per line (commas and semicolons also separate entries); the port defaults to 6053, and an IPv6 address goes in brackets (`[2001:db8::7]:6053`) |
| `ExportUnknownDevices` | Boolean | no | `false` | Also import unmapped sensors and binary sensors, and one device per mDNS-discovered node carrying its address and port, as *Unknown* devices; meant for debugging |

Static hosts are connected in addition to mDNS discovery. A duplicate entry (the same host, ignoring case)
is ignored, an entry that cannot be parsed is skipped, and an unreachable host keeps retrying without
affecting the others.

### API encryption keys

A node configured with `api: encryption: key:` accepts only encrypted connections. Give the plugin that
node's key with the **Set node API encryption key** instance action: enter the node id from the *Observed
devices* view (the node's MAC for a discovered node, the host as written for a static one) and the base64
`key` from the node's YAML (44 characters, 32 bytes). Each node has its own key. **Remove node API
encryption key** deletes it.

Keys are stored encrypted in the plugin's object storage and are never logged or shown again; the *API
encryption keys* view lists which nodes have one. Setting or removing a key reconnects the node at once on
the replica that holds its connection. If another replica holds it, that replica uses the new key on its
next connection attempt; a node waiting for a key retries at least once a minute.

### BLE bindkeys

An encrypted Xiaomi MiBeacon sensor needs its 16-byte AES bindkey before its readings can be decrypted.
Use the **Set device bindkey** action with the sensor's MAC as six colon-separated hex bytes
(`AA:BB:CC:DD:EE:FF`) and the bindkey as 32 hex characters. **Remove device bindkey** deletes it, and the
*Provisioned bindkeys* view lists the addresses that have one. Bindkeys are stored encrypted and never logged
or shown.

A change applies at once only on the replica that served the action: if that replica holds the proxy's
connection, the next advertisement decodes without a restart. Another replica picks up a new bindkey at its
next node reconnect, and keeps decoding with a removed one until it restarts.

## Permissions

| Permission | Required | Used for |
|---|---|---|
| `storage` | yes | API encryption keys, BLE bindkeys and the switch channel numbers |

The plugin makes no HTTP calls; the native API is raw TCP.

## Devices and capabilities

The node id is the `mac` value of the node's mDNS record as advertised, when it is a MAC (12 hex digits, optionally
with `:` or `-` between bytes); otherwise, or when the record has none, its advertised name, with `/`, `#`, `+` and
control characters replaced by `_`. A static node's id is its host. Entities appear as devices with the source id
`<node>/<object_id>`:

| ESPHome entity | Reeve device |
|---|---|
| `sensor` | Sensor, by device class: temperature, humidity, illuminance, battery, carbon dioxide, VOC, PM1, PM2.5, PM10, AQI, sound pressure, power, energy, voltage, current |
| `binary_sensor` | Sensor (motion, occupancy, presence, moisture as leak, vibration, tamper, door/window/opening/garage door as contact), gas detector (`gas`), smoke/CO detector (`smoke`, `carbon_monoxide`) |
| `switch` | All switches of a node form one switch device `<node>/#switches`, one channel per switch, named after the node |
| `light` | Light: on/off, brightness for any colour mode beyond on/off, colour temperature, RGB for an RGB colour mode, effects |
| `cover` | Cover: open/close, stop when supported, position and tilt in percent when supported |
| `fan` | Fan: on/off, preset modes, and a speed percentage when the fan has speed levels |
| `climate` | Thermostat: current temperature when reported, a target or a heating/cooling setpoint pair, and the modes the entity lists |
| `lock` | Lock: locked, unlocked, jammed |

Limits that keep a misbehaving node, or an attacker on the LAN or in Bluetooth range, from exhausting the host:
an entity whose object id has characters outside `A-Z a-z 0-9 _ -` (or is longer than 128) is skipped; a node that
lists more than 1024 entities is disconnected before it is initialised; each Bluetooth proxy keeps at most 512 BLE
devices, dropping the least recently heard one; and at most 256 mDNS-discovered nodes are connected per instance
(static nodes do not count). When that cap is full, a discovered node that never completed a handshake and has not
been advertised for 15 minutes gives up its slot to a newly advertised node.

mDNS is unauthenticated, and these checks do not make it trustworthy. An answer that names a known node at a new
address moves the node only while its current connection is down: a node that really moved drops its old
connection, and the next scan reconnects it at the new address. A node without an API encryption key can still be
impersonated by any host that answers at its address; set a key on every node you rely on.

Sensors and binary sensors of another device class are not imported but stay listed in *Observed devices*,
and `ExportUnknownDevices` imports them as *Unknown* devices. Text sensors and other entity types are ignored.

Readings are converted to canonical units: temperatures to °C (from `°F` or `K`), power to W, energy to
Wh, voltage to V and current to A. A sensor that reports no reading has no value rather than zero.

A switch channel number is assigned once per switch and never changes or gets reused: a switch added later
takes the next free number, and a removed one keeps its number reserved. After a connect the switch device
is reported once every switch has sent its state; a switch that has not reported yet reads as off.

A fan's percentage maps onto its discrete speed levels: a command goes out as the nearest level, at least 1,
and 0 % switches the fan off. A thermostat's combined heat-cool mode has no Reeve counterpart and is not
offered.

When the connection to a node drops, all of its devices are marked unavailable, and they come back with the
first state after the reconnect. A node that declares deep sleep is never marked unavailable on a drop,
because it disconnects between wake-ups.

### Bluetooth proxy sensors

A node with Bluetooth proxy features enabled relays the BLE advertisements it hears on the same API
connection, as raw advertisements; this needs ESPHome 2023.6 or later on the node, and an older proxy logs a
warning and relays nothing. A peripheral appears as a sensor device only once a MiBeacon or BTHome advertisement from it
decodes into a reading; phones, watches and beacons never become devices. Relayed sensors report
temperature, humidity, illuminance and battery. Its source id is
`<node>/ble/<MAC>`. An encrypted MiBeacon sensor without a bindkey is listed under *BLE peripherals
awaiting a bindkey* in the *Observed devices* view instead (up to 64 per node).

A sensor silent for an hour is forgotten, and at most 512 are tracked; past that, the one heard least
recently goes. A forgotten sensor that comes back is announced again.

## Commands

Every entity takes Reeve's typed commands for its device type. A switch channel also accepts a plain
on/off command. A command the entity cannot carry out is refused rather than dropped: a channel or preset
that does not exist, a stop to a cover that cannot stop, a position to one that cannot position, a mode
the thermostat does not list, or a percentage to a fan without speed levels.

With several Reeve replicas, a command that reaches a replica without the node's connection is forwarded to
the replica that holds it; the outcomes are described in
[replicas](../../docs/operations/configuration.md#replicas). The plugin never resends a command.

## Views

| View | Shows |
|---|---|
| Observed devices | Every node and entity this replica sees, whether each entity was imported, each node's status, and BLE sensors waiting for a bindkey |
| Provisioned bindkeys | BLE addresses with a stored bindkey |
| API encryption keys | Node ids with a stored API encryption key |

*Observed devices* shows only the nodes whose connection this replica holds.

## Health

The health message reads `Connected: <connected>/<held>, AuthFailed: <n>`, followed by
`EncryptionKeyRequired`, `EncryptionKeyRejected` and `EncryptionKeyUnavailable` counts when they are nonzero.
The instance is Healthy while every node this replica holds is connected and has listed its entities, and
Degraded otherwise.

| Node status (Observed devices) | Meaning | What to do |
|---|---|---|
| Encryption key required | The node accepts only encrypted connections and has no key | Set its API encryption key |
| Encryption key rejected | The node refused the key | Set the key from the node's current YAML |
| Encryption not enabled on node | A key is set, but the node answered in plaintext | Remove the key, or enable encryption on the node |
| Encryption key unavailable | The stored key cannot be read, or is not 32 bytes | Check plugin storage, or set the key again; the node is not dialled in plaintext meanwhile |
| A different node answers at this address | The node's encrypted hello names another MAC than the node id (checked only for mDNS nodes, whose id is a MAC) | The address now belongs to another node; wait for the next mDNS scan |
| Auth failed | The node asks for an API password | Replace the password with API encryption; the plugin redials the node about once a second meanwhile |

## Limits

- BLE decoding covers MiBeacon (with a bindkey when encrypted) and unencrypted BTHome only.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| A node never appears | mDNS probably does not reach the backend. Add the node under `StaticHosts`. |
| A node shows *Encryption key required* after you removed its key | The node still requires encryption. Set a key again, or remove `encryption:` from its YAML. |
| A diagnostic entity is missing | Its device class has no Reeve counterpart. It is listed in *Observed devices*; turn on `ExportUnknownDevices` only to debug. |
| A BLE sensor does not appear | It appears only after an advertisement decodes; an encrypted Xiaomi sensor waits for its bindkey under *BLE peripherals awaiting a bindkey*. |
| A node reconnects ever more slowly | It keeps closing the connection before sending a complete message, or sends data that breaks the API framing; something other than ESPHome may be listening on its port. The backend log line for the node names the failure. |
| Switch channel numbers change after a restart | The channel map could not be saved to object storage and lived only in memory; the backend log warns `Could not persist the channel numbers`. Check that the plugin has `storage` and that object storage works. |
| New nodes are discovered only once, after start | `MdnsScanIntervalMinutes` is negative. Set it to 1 or more. |

## How it works

Connection ownership, the wire protocol and the encryption handshake are described in the
[reference page](../../docs/reference/esphome.md).
