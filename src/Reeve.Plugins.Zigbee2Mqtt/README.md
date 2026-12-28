# Zigbee2MQTT

Brings the devices of a [Zigbee2MQTT](https://www.zigbee2mqtt.io/) bridge into Reeve over MQTT and lets you
control them from there. The plugin reads the bridge's device list from `bridge/devices`, follows each
device's state and availability topics, and sends commands to the device's `/set` topic. Pairing,
permit-join and network settings stay in Zigbee2MQTT.

One instance is one bridge, identified by its topic prefix on one broker.

## Requirements

- A Reeve host with Reeve SDK 1.17.2 support.
- A running Zigbee2MQTT bridge and the MQTT broker it publishes to. Reeve ships no broker of its own.
- Every Reeve backend replica must reach the broker at the address in `Host`. A loopback address such as `localhost`
  names the replica itself.

## Installation

Install **Zigbee2MQTT** from the plugin marketplace in Reeve, where the official index lists it, then add an
instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/zigbee2mqtt`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `Host` | Text | yes | — | The broker's host name or IP address, for example `192.168.1.20` or `broker.local`, with no scheme, port or path |
| `Port` | Integer | no | empty | The broker's port; empty means 1883, or 8883 with `UseTls` on |
| `TopicPrefix` | Text | yes | `zigbee2mqtt` | The bridge's base topic; must match `mqtt.base_topic` in Zigbee2MQTT |
| `Username` | Text | no | — | Broker user name |
| `Password` | Password | no | — | Broker password, stored encrypted |
| `UseTls` | Boolean | no | `false` | Connect with TLS; the broker's certificate is checked against the server's trust store or `CaFile` |
| `CaFile` | Text | no | — | Path, on the Reeve server, of the CA certificate the broker's certificate chains to; used only with TLS |
| `UseMqtt5` | Boolean | no | `false` | Speak MQTT 5 instead of 3.1.1. The broker then reports a command that it does not allow, so the command fails, and `CommandExpirySeconds` reaches the broker |
| `CommandExpirySeconds` | Integer | no | `60` | Message expiry on `/set` publishes, so a command the broker could not deliver in time is dropped instead of acting later; `0` or less disables it |

How long a missing device is kept before it is removed (see [Removed devices](#removed-devices)) is 10
minutes. The plugin reads `RemovalGraceMinutes` (whole minutes above 0) when the instance configuration holds
that key, but the form does not offer it.

An empty `Host`, or a `Host` with a scheme, port or path, makes the instance NotConfigured
with a message naming the problem; it then connects to nothing.

## Permissions

The plugin requests no permission. It connects to the broker named in `Host` with its own MQTT client, so the
backend's host list and address check do not apply to that connection
([MQTT plugins](../../docs/architecture/mqtt-plugins.md#the-plugin-owns-the-connection)).

## Devices and capabilities

Each device in `bridge/devices` becomes a Reeve device whose source id is its IEEE address; the friendly
name stays the MQTT topic. A message from a device the bridge has not described yet is reported under its
friendly name. Friendly names may contain `/`.

The device type comes from the device's `exposes` list. Recognised types are light, climate (thermostat),
vacuum, valve, cover, siren, lock, fan, water heater, humidifier, media player, smoke and CO detector, gas
detector, outlet (a switch with metering), switch (including multi-gang switches), sensor, alarm control
panel and scene controller (remotes and buttons). The coordinator appears as its own device with its
firmware version and network address. Exposes with no canonical mapping are kept as unmapped properties of
the device.

- A light's brightness is shown as 0–100 % and sent on Zigbee2MQTT's 0–254 scale. Colour is reported as
  RGB together with the native hue/saturation or x/y, and sent as RGB, which Zigbee2MQTT converts for the
  bulb.
- Each gang of a multi-gang switch is a channel. Its source id is the endpoint of its `state_<endpoint>`
  expose (for example `l1`), or `state` for a single bare `state`. Channels are numbered from 1; scenes,
  automations and blueprint inputs bind to that number.
- A remote's `action` raises a device event: single, double and triple press, hold and release, a scene
  (`scene_<id>`), or a raw event carrying any other action value. Only a live `action` counts; a retained one that the
  broker replays on reconnect does not fire automations again. A remote reports events only: its battery and
  other attributes are listed but carry no value.
- Battery comes from the numeric battery expose. A device with only a coarse battery enum reports an
  approximation: `low` 10 %, `medium`/`middle` 50 %, `high` 100 %.
- `last_seen`, when the bridge publishes it (ISO 8601 or epoch milliseconds), is used as the time of the
  reading.

A canonical command that resolves to nothing the device can do fails, with nothing published. So does one for
a device the plugin has no discovery record for (`No Zigbee2MQTT discovery record for '…'`).

### Removed devices

A device that drops out of `bridge/devices`, or that the bridge reports as leaving the network, is removed
from Reeve after `RemovalGraceMinutes`, together with its scenes, cloud exposure and history. A successful
removal in Zigbee2MQTT (`bridge/response/device/remove`) removes it at once.

A snapshot that would remove more than half of three or more known devices, or that lists only the
coordinator while two or more devices are known, is treated as a bridge fault: its present devices are
still discovered, but nothing is removed and a warning is logged once.

A device deleted in Reeve comes back on the next Resync or plugin restart while the bridge still lists it.

## Health

| State | When |
|---|---|
| NotConfigured | `Host` is empty or not a bare address |
| Unknown | `Not started.`, `Stopped.`, or `Waiting for the ingest lease.` |
| Healthy | `Connected to <host>:<port>.` on the replica holding the broker connection, or `Standby: …` on every other replica |
| Degraded | `Connecting to MQTT broker <host>:<port>.` while the connection is down or cannot be established; `The MQTT broker <host>:<port> refuses the login. Check the user name and password.`; `The MQTT broker <host>:<port> does not accept MQTT …`; `Connected to <host>:<port>, but the broker refuses <n> subscription(s) …`; `The ingest lease could not be checked (…); retrying.`; `The ingest lease loop failed (…); retrying.` |
| Unhealthy | `Bridge state reported '<state>'.` when `bridge/state` is not `online`; `Could not connect to the MQTT broker <host>:<port>: …` when the backend refused to create the connection |

While the broker cannot be reached or `bridge/state` is not `online`, the devices of the instance are offline. They
return with it, except those that their own availability topic reports offline.

Health is per replica. With several replicas, only one holds the broker connection; the others report
Healthy standby and say nothing about the bridge.

## Limits

- The plugin does not manage the bridge: no pairing, permit-join, OTA or network settings.
- Interview requests are not supported.
- A friendly name that contains `/` together with `+`, `#` or a NUL character cannot be subscribed and is
  skipped with a warning.
- A command to a device whose id holds `+`, `#`, a NUL character or an empty topic level is refused.
- A `bridge/devices` snapshot that lists more than 4096 devices is ignored with a warning, an instance tracks
  at most 4096 devices, and at most 1024 exposes are read per device. An entry that cannot be read is skipped
  without stopping the rest.
- A device that leaves the bridge while no replica is connected, or just before a failover or restart, is
  not removed, because the new connection knows only the devices it has seen. Delete it in Reeve.

## Troubleshooting

| Symptom | Fix |
|---|---|
| NotConfigured: `Host` | Enter the broker's address alone, with no scheme, port or path. |
| Degraded: `Connecting to MQTT broker …` that does not clear | The broker is unreachable, or it refuses the connection or the TLS handshake. The backend log shows the plugin's failed connect attempts; check `Host`, `Port` and the TLS settings. |
| Degraded: `The MQTT broker … refuses the login. …` | Correct `Username` and `Password`. The message clears once the broker accepts them. |
| Degraded: `The MQTT broker … does not accept MQTT …` | Switch `UseMqtt5` as the message says. |
| Degraded: `Connected to …, but the broker refuses <n> subscription(s) …` | Let the broker's user read the topics the backend log names. The plugin asks again on its own. |
| `The MQTT broker does not allow this message (…)` on a command | Let the broker's user publish to the command topics. The broker says so only with `UseMqtt5` on. |
| Unhealthy: `Could not connect to the MQTT broker …` | The plugin could not build its MQTT client, usually because the CA file in `CaFile` cannot be read. |
| Unhealthy: `Bridge state reported 'offline'`, and every device is offline | Zigbee2MQTT itself is down or disconnected from the broker. Start it; the devices return on their own. |
| No devices appear, health `Connected to …` | `TopicPrefix` does not match the bridge's base topic, or the bridge has not published `bridge/devices` yet. Run Resync. |
| A command fails with "No replica ran the call" or "may have run" | See [replicas](../../docs/operations/configuration.md#replicas). |
| A command fails with `No Zigbee2MQTT discovery record for '…'` | The device has not been described by the bridge since the connection opened. Run Resync. |

## How it works

Connection ownership, topic routing and state mapping are described on the
[reference page](../../docs/reference/zigbee2mqtt.md).
