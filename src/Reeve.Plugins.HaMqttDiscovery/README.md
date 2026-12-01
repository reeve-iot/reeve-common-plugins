# Home Assistant MQTT Discovery

Adds devices that announce themselves with
[Home Assistant MQTT discovery](https://www.home-assistant.io/integrations/mqtt/#mqtt-discovery) to Reeve,
with no manual setup. ESPHome, Tasmota, Shelly, Zigbee2MQTT and many other producers publish this format. The
plugin subscribes to the retained discovery configs, registers each component, follows its state and
availability topics, and sends commands to its command topics.

One instance is one discovery prefix on one broker.

## Requirements

- Reeve 1.0.0 or later.
- An MQTT broker that the devices publish to, reachable from the Reeve backend over the network. A loopback
  address such as `localhost` is closed to plugin egress.
- Devices with discovery enabled, publishing under the same prefix as `DiscoveryPrefix`.

## Installation

Install **Home Assistant MQTT Discovery** from the plugin marketplace in Reeve, where the official index lists
it, then add an instance under Integrations. The release artifact is
`ghcr.io/reeve-iot/reeve-common-plugins/ha-mqtt-discovery`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `Host` | Text | yes | — | The broker's host name or IP address, for example `192.168.1.20` or `broker.local`, with no scheme, port or path |
| `Port` | Integer | no | empty | The broker's port; empty means 1883, or 8883 with `UseTls` on |
| `DiscoveryPrefix` | Text | yes | `homeassistant` | The prefix the devices publish their configs under |
| `RetainedConfigSettleSeconds` | Integer | no | `2` | Buffered devices are numbered and published once no config has been buffered, for any device, for this long; a value of 0 or less uses the default |
| `RetainedConfigSettleMaximumSeconds` | Integer | no | `30` | Longest a device stays buffered, counted from its own first buffered config; a value of 0 or less uses the default |
| `Username` | Text | no | — | Broker user name |
| `Password` | Password | no | — | Broker password, stored encrypted |
| `UseTls` | Boolean | no | `false` | Connect with TLS; the broker's certificate is checked against the server's trust store or `CaFile` |
| `CaFile` | Text | no | — | Path, on the Reeve server, of the CA certificate the broker's certificate chains to; used only with TLS |
| `UseMqtt5` | Boolean | no | `false` | Speak MQTT 5; needed for `CommandExpirySeconds` to reach the broker |
| `CommandExpirySeconds` | Integer | no | `60` | Message expiry on command publishes, so a command the broker could not deliver in time is dropped instead of acting later; `0` or less disables it |

An empty `Host`, a `Host` with a scheme, port or path, or a loopback `Host` makes the instance
NotConfigured with a message naming the problem; it then connects to nothing.

## Permissions

| Permission | Why |
|---|---|
| `mqtt.outbound` with host `config:Host:host` | Connect to the broker named in `Host`, on any port. No other host is reachable. |
| `settings` | Store the channel numbers of multi-channel switches, so they survive restarts and failovers. |

## Devices and capabilities

Components that share a device (`device.identifiers`, then `device.connections`) become one Reeve device. Its
source id is the first identifier (a single string, or the first entry of the list; an entry that is itself a
pair becomes `<a>_<b>`), else the first connection as `<type>_<value>`, else the component's `unique_id`, else
`<component>_<node id>_<object id>`, or `<component>_<object id>` when the topic has no node id.

The device type is chosen from its components in this order: `light`, `climate`, `cover`, `lock`, `fan`, a
smoke or CO `binary_sensor`, a gas `binary_sensor`, `switch` with power metering (outlet), `switch`,
`sensor`/`binary_sensor`, and `number`/`select` controls. The other components of the device are kept as
unmapped properties.

### What is read from a config

The abbreviated keys of Home Assistant's table (`stat_t`, `cmd_t`, `uniq_id`, `dev` with `ids`, `mf`, `mdl`,
the `avty` list with `t`, and the rest) are expanded, and a `~` at the start or end of any `…topic` value is
replaced by the base topic.

A device-based config on `<prefix>/device/<object id>/config` with a `cmps` map is read as one config per
component. Each takes its platform from `p` and inherits the device-level `dev`, `o`, `~`, `qos`, `encoding`,
`state_topic`, `command_topic` and availability options unless it sets its own. A component left with only
`p`, or missing from a re-published config, is removed; an empty payload removes them all. A component without
`p` makes the whole config refused, with a warning.

The first `availability` entry with a topic, or `availability_topic`, is followed. Its payload, after the
entry's `value_template` or `availability_template`, marks the device online when it equals
`payload_available` (default `online`) and offline when it equals `payload_not_available` (default `offline`).
Any other payload is ignored.

A binary sensor compares the value with `payload_on` (default `ON`) and `payload_off` (default `OFF`), given as
strings, booleans or numbers, ignoring case; any other value is ignored. A Zigbee2MQTT door sensor
(`payload_on: false` on `contact`) therefore reports open when `contact` is false.

Power, energy, voltage and current are converted from the unit the sensor declares, so a millivolt battery
sensor reads correctly. A sensor in `°F` and a climate with `temperature_unit: F` report Celsius, and the
climate's `min_temp`/`max_temp` range is converted too; a setpoint is sent back in Fahrenheit, rounded to
`temp_step` (default 1). A climate without `temperature_unit` is taken as Celsius.

When several sensors of a device map to the same reading, such as the phases of a three-phase meter, the one
whose unique id (or object id) sorts first, ignoring case, is the device's reading. For power, energy, current
and voltage a numeric sensor wins over a binary sensor of the same class. Each other one keeps its own key,
`<class>_<object id>`, as an unmapped property.

Every component subscribed to a state topic receives each message and reads its own value through its
template. A climate topic with no template of its own uses the climate's `value_template`.

Lock, cover (including a custom stop payload), fan and climate commands go out with the payloads and modes the
config declares. A fan percentage is scaled into the device's own speed range, rounded and clamped. A
thermostat that can cool declares dual setpoint topics instead of a single one.

### Templates

Templates are matched against a small grammar, not run by a template engine.

A value template may select a value: `{{ value }}` or `{{ value_json.<path> }}`, where the path chains
`.name`, `['name']`, `["name"]` and `[index]`, optionally followed by `| is_defined`, by `| float` or `| int`
(each with an optional default argument), and by `| round(n)` with `n` a whole number from 0 to 15. A payload
without the selected key leaves the value unchanged. Any other template (arithmetic, conditionals, other
filters, `{% … %}` blocks) is refused: that one value is not read, the rest of the device still is, and a
warning names the template.

A command template (`command_template` and the per-topic ones such as `brightness_command_template`,
`temperature_command_template` and `set_position_template`) may be literal text with `{{ value }}`
placeholders, each optionally followed by `| int`, `| float` or `| round(n)`, and by `| default(<literal>)`,
which has no effect. The placeholder receives the payload that would otherwise be sent, and the result is
trimmed. `set_position_template` also accepts `{{ position }}`. Any other command template is refused: that
command topic is not used, its feature is not offered as controllable, and a warning names the template.

### Lights

- The default schema reads brightness, colour temperature and effect from their own topics, and colour from
  the `rgb_…`, `hs_…` or `xy_…` topics in their comma-separated format; a colour command is sent the same way.
- A `schema: json` light reads `state`, `brightness`, `color_temp`, `effect` and the `color` object
  (`r`/`g`/`b`, `x`/`y` or `h`/`s`) from its state topic and takes each command as one JSON object. Its
  features follow `supported_color_modes`: brightness for any mode beyond `onoff` (or `brightness: true`),
  colour temperature for `color_temp` (in kelvin when `color_temp_kelvin` is set), and colour for `rgb`,
  `rgbw`, `rgbww`, `hs` or `xy`, sent in the first of RGB, HS or XY that the light lists.
- White channels are not controlled.
- A `schema: template` light is refused with a warning.

### Channel numbers

Each switch or outlet channel has a number, stored per instance and keyed by the component's `unique_id` (or
object id). The first retained burst is numbered in case-insensitive object-id order; a later component takes
the number after the device's highest one. Removing a component does not free its number, and re-adding the
same key restores it. Scenes, automations and blueprint inputs bind to these numbers, and a switch keeps its
number across restarts and failovers.

### Commands and Resync

A command fails, with nothing published, when the device has no discovery record or no command topic for it,
when it resolves to nothing the device can do, or when its command template is refused.

The broker connection publishes a retained `online` birth on `<DiscoveryPrefix>/status` when it opens and
leaves a retained `offline` as its last will on the same topic. Only the replica holding the connection
publishes them, and a new holder publishes `online` again. Resync re-publishes the birth, which makes producers
that follow the birth convention re-send their configs. On a broker shared with Home Assistant this is Home
Assistant's own status topic: each Reeve birth makes the producers re-send their configs, and when Reeve's
connection drops its retained `offline` replaces Home Assistant's retained status.

## Health

| State | When |
|---|---|
| NotConfigured | `Host` is empty, not a bare address, or loopback |
| Unknown | `Not started.` or `Waiting for the ingest lease.` |
| Healthy | `Connected to <host>:<port>.` on the replica holding the broker connection, or `Standby: …` on every other replica |
| Degraded | `Connecting to MQTT broker <host>:<port>.` while the connection is down or cannot be established; `<n> device(s) wait for their channel numbers to be saved; …`; the lease could not be checked; `The ingest lease loop failed (…); retrying.` |
| Unhealthy | `Could not connect to the MQTT broker <host>:<port>: …` when the backend refused to create the connection, or the stored channel map could not be read |

Health is per replica. With several replicas, only one holds the broker connection.

## Limits

- Interview requests are not supported.
- Only the template forms above are understood.
- Readings carry no device timestamp, so each one is timed at receipt. A retained state replayed after a
  reconnect or failover is timed at the replay.
- Anything that can publish under the discovery prefix can add devices, so the plugin bounds what one
  publisher can make it hold. It ignores, with a warning:
  - a component config longer than 16,384 characters, whether it arrives on its own or as one component of a
    device config once the device's shared keys are copied into it;
  - a device config longer than 262,144 characters, with more than 512 components, or whose components add
    up to more than 4,194,304 characters;
  - components beyond 512 per device or 8192 per instance, device configs beyond 4096 per instance, and state
    and availability topics beyond 16,384 per instance;
  - configs beyond 8192 buffered across all devices while retained configs settle. A config that replaces one
    already buffered is always taken.

  Text fields and templates longer than 4096 characters are treated as absent, and list fields such as modes
  and options keep at most 256 entries of at most 256 characters. A device keeps at most 1024 state keys.
- A state or availability topic that holds `+` or `#`, starts with `$`, or is a config topic under the
  discovery prefix is not subscribed to. `DiscoveryPrefix` itself cannot hold `+` or `#` or start with `$`.
  The plugin unsubscribes from a topic once no component reads it any more.

## Troubleshooting

| Symptom | Fix |
|---|---|
| NotConfigured: `Host` | Enter the broker's network address. `localhost` and other loopback addresses are refused. |
| Degraded: `Connecting to MQTT broker …` that does not clear | The broker is unreachable, or it refuses the login or the TLS handshake, or `Host` resolves to an address closed to plugin egress. The backend log shows the failed connect attempts; check `Host`, `Port`, the credentials and the TLS settings. |
| Unhealthy: `Could not connect to the MQTT broker …` | The backend refused to create the connection, usually because the `config:Host:host` host was not granted at install. |
| No devices appear, health `Connected to …` | `DiscoveryPrefix` does not match what the devices publish, or discovery is off on the devices. Run Resync to ask them to re-send. |
| A value never updates, and the log names a template | The component uses a template outside the supported grammar. Change it on the device if you can. |
| A device appears only after up to 30 s | Its configs are still arriving; it is published when they settle or after `RetainedConfigSettleMaximumSeconds`. |
| A command fails with `No Home Assistant discovery record with command topics for '…'` | The device is not registered yet, typically right after a failover while the retained configs settle. Send it again once the device appears. |
| A command fails with "No replica ran the call" or "may have run" | See [replicas](../../docs/operations/configuration.md#replicas). |

## How it works

Connection ownership, settling, channel-number storage and reported keys are described on the
[reference page](../../docs/reference/ha-mqtt-discovery.md).
