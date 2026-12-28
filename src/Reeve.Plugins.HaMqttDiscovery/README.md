# Home Assistant MQTT Discovery

Adds devices that announce themselves with
[Home Assistant MQTT discovery](https://www.home-assistant.io/integrations/mqtt/#mqtt-discovery) to Reeve,
with no manual setup. ESPHome, Tasmota, Shelly, Zigbee2MQTT and many other producers publish this format. The
plugin subscribes to the retained discovery configs, registers each component, follows its state and
availability topics, and sends commands to its command topics.

One instance is one discovery prefix on one broker.

## Requirements

- A Reeve host with Reeve SDK 1.17.2 support.
- An MQTT broker that the devices publish to, reachable from every Reeve backend replica at the address in
  `Host`. A loopback address such as `localhost` names the replica itself.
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
| `UseMqtt5` | Boolean | no | `false` | Speak MQTT 5 instead of 3.1.1. The broker then reports a command that it does not allow, so the command fails, and `CommandExpirySeconds` reaches the broker |
| `CommandExpirySeconds` | Integer | no | `60` | Message expiry on command publishes, so a command the broker could not deliver in time is dropped instead of acting later; `0` or less disables it |
| `AllowedCommandTopics` | Text | no | `*` | Topic patterns that a device's command topics must match; see [Allowed command topics](#allowed-command-topics) |

An empty `Host`, or a `Host` with a scheme, port or path, makes the instance
NotConfigured with a message naming the problem; it then connects to nothing.

## Permissions

| Permission | Why |
|---|---|
| `settings` | Store the channel numbers of multi-channel switches, so they survive restarts and failovers. |

## Devices and capabilities

Components that share a device (`device.identifiers`, then `device.connections`) become one Reeve device. Its
source id is the first identifier (a single string, or the first entry of the list; an entry that is itself a
pair becomes `<a>_<b>`), else the first connection as `<type>_<value>`, else the component's `unique_id`, else
`<component>_<node id>_<object id>`, or `<component>_<object id>` when the topic has no node id.

The device type is chosen from its components in this order: `light`, `climate`, `cover`, `lock`, `fan`, `valve`,
`humidifier`, `water_heater`, `vacuum`, `alarm_control_panel`, a smoke or CO `binary_sensor`, a gas
`binary_sensor`, `switch` with power metering (outlet), `switch`, and a sensor for everything else that has a
state. The other components of the device, and readings Reeve has no capability for, are kept as unmapped
properties; one whose component has a command topic, such as a `number` or a `select`, is writable. A device with
no state at all, such as a lone `button`, is added as an unknown device that cannot be controlled.

### What is read from a config

The abbreviated keys of Home Assistant's table (`stat_t`, `cmd_t`, `uniq_id`, `dev` with `ids`, `mf`, `mdl`,
the `avty` list with `t`, and the rest) are expanded, and a `~` at the start or end of any `…topic` value is
replaced by the base topic.

A device-based config on `<prefix>/device/<object id>/config` with a `cmps` map is read as one config per
component. Each takes its platform from `p` and inherits the device-level `dev`, `o`, `~`, `qos`, `encoding`,
`state_topic`, `command_topic` and availability options unless it sets its own. A component left with only
`p`, or missing from a re-published config, is removed; an empty payload removes them all. A component without
`p` makes the whole config refused, with a warning.

A component belongs to the config topic that describes it, and an empty payload removes only what came from its own
topic. When several topics describe the same component (the same `unique_id`, or the same platform and object id, on the
same device), a device-based config goes before a single one, and otherwise the config received last counts. The others
wait: when the topic in force is emptied or drops the component, the next one carries it on. A device can therefore move
between single topics and a device-based config without leaving Reeve, whether the new config comes before or after the
old topics are emptied; to empty them first, publish Home Assistant's `{"migrate_discovery": true}` on them before. That
payload is not a component: its topic gives up what it described, which stays as it is until another config describes it.

A switch with a `unique_id` is known by that alone: switches with the same object id under different node ids are
separate channels. An old topic that still describes a switch under another `unique_id` is a channel of its own too;
empty the topic on the broker.

Every `availability` entry with a topic, or `availability_topic`, is followed. A payload, after the entry's
`value_template` or `availability_template`, means online when it equals `payload_available` (default `online`)
and offline when it equals `payload_not_available` (default `offline`). Any other payload is ignored.
`availability_mode` says how several topics count together:

| Mode | The device is online when |
|---|---|
| `latest` (default) | the last payload received on any of the topics says so |
| `any` | at least one topic says so |
| `all` | every topic says so |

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
config declares. A fan's speed is shown and set in percent and scaled to and from the device's own speed range; a
reported speed above that range is taken as a percentage already. A thermostat's `heat_cool` mode is Reeve's
automatic mode, unless the thermostat offers `auto` too. Its low and high setpoints are shown, and can be set when
the config names their command topics.

A valve with `reports_position` is shown and set in percent open. A water heater is on in every mode except `off`.
A vacuum offers the commands its `supported_features` list. An alarm panel is read-only, because Reeve has no code
to send.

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
trimmed. `set_position_template` also accepts `{{ position }}`. A lock's `command_template` also accepts
`{{ code }}`, which renders as nothing. Any other command template is refused: that
command topic is not used, its feature is not offered as controllable, and a warning names the template.

### Lights

- The default schema reads brightness, colour temperature and effect from their own topics, and colour from
  the `rgb_…`, `hs_…` or `xy_…` topics in their comma-separated format; a colour command is sent the same way.
- A `schema: json` light reads `state`, `brightness`, `color_temp`, `effect` and the `color` object
  (`r`/`g`/`b`, `x`/`y` or `h`/`s`) from its state topic and takes each command as one JSON object. Its
  features follow `supported_color_modes`: brightness for any mode beyond `onoff` (or `brightness: true`),
  colour temperature for `color_temp` (in kelvin when `color_temp_kelvin` is set), and colour for `rgb`,
  `rgbw`, `rgbww`, `hs` or `xy`, sent in the first of RGB, HS or XY that the light lists.
- Every JSON command carries `state`, so a brightness, colour or effect command turns the light on.
- White channels are not controlled.
- A `schema: template` light is refused with a warning.

### Channel numbers

Each switch or outlet channel has a number, stored per instance and keyed by the component's `unique_id` (or
object id). The first retained burst is numbered in case-insensitive object-id order; a later component takes
the number after the device's highest one. Removing a component does not free its number, and re-adding the
same key restores it. Scenes, automations and blueprint inputs bind to these numbers, and a switch keeps its
number across restarts and failovers.

### Allowed command topics

A discovery config names the topics its commands go to, and anything that can publish under the discovery prefix
can write a config. `AllowedCommandTopics` limits where those commands may go. It covers every topic the plugin
publishes a command to: `command_topic`, `set_position_topic`, `set_fan_speed_topic` and each `…_command_topic` it
reads (`brightness_`, `color_temp_`, `rgb_`, `hs_`, `xy_`, `effect_`, `temperature_`, `temperature_low_`,
`temperature_high_`, `mode_`, `fan_mode_`, `preset_mode_`, `percentage_`, `target_humidity_` and
`power_command_topic`), after `~` is expanded.
The plugin publishes to no other device-supplied topic.

The value is a list of patterns separated by commas or line breaks; spaces around a pattern are ignored, so a
pattern cannot hold a comma or start or end with a space. A topic is allowed when it matches at least one pattern.
Matching is case-sensitive, like MQTT, and covers the whole topic; every character other than the three
wildcards matches only itself.

| Wildcard | Matches | Example |
|---|---|---|
| `*` | any run of characters, `/` included, the empty run too; may stand anywhere, several times | `*` matches every topic. `a/*` matches `a/`, `a/b` and `a/b/c`, not `a`. `cmnd/tasmota_*/POWER` matches `cmnd/tasmota_1/POWER`, and also `cmnd/tasmota_a/b/POWER` |
| `+` | exactly one level, which may be empty; must fill a whole level | `a/+/set` matches `a/b/set` and `a//set`, not `a/b/c/set` or `a/set` |
| `#` | its parent level and any number of levels below it; must fill the last level | `a/#` matches `a`, `a/b` and `a/b/c`, not `ab`. `#` alone matches every topic |

- A missing value, or one of white space only, means `*`, every topic. A value of separators only, such as a lone `,`
  or a line break, is an empty list: no command topic is allowed, and every device is read-only.
- At most 32 patterns of at most 256 characters each. A `+` or `#` that does not fill a level as above, a
  pattern that is too long, or too many patterns make the instance NotConfigured with a message naming the
  pattern.
- Whatever the list says, a command topic is never used when it is empty, holds `+`, `#` or NUL, holds a control
  character, a Unicode line or paragraph separator, a format character (category Cf: bidirectional controls,
  zero-width joiners, the soft hyphen, tag characters) or a lone surrogate, starts with `$`, is a config topic under the discovery prefix (`<DiscoveryPrefix>/…/config`), or is
  `<DiscoveryPrefix>/status`. These last two are compared ignoring case.

A command topic that is refused is not used, as if the config had not named it: the device is still added and
read, but the feature that topic serves is not offered as controllable, and a command for it fails with nothing
published. This holds as well when a component that had an allowed topic is re-published with a refused one: its
earlier topic is dropped too. Of the colour topics, the first of `hs_`, `xy_` and `rgb_command_topic` that the
config names and the list allows is used.

Each time a config with a refused topic is read, a warning names the component, the config key, the topic and the
reason. The plugin's diagnostics list the allowed patterns (`allowedCommandTopics`), the number of refusals since
start, where a config read again counts again (`refusedCommandTopicCount`), and the 32 most recent distinct
refusals (`recentRefusedCommandTopics`).

The default `*` keeps every existing install working. To tighten it, allow the topic prefixes your producers use,
for example:

| Producer | Pattern |
|---|---|
| Zigbee2MQTT (base topic `zigbee2mqtt`) | `zigbee2mqtt/+/set`, `zigbee2mqtt/+/set/+`; a friendly name with `/` in it needs `zigbee2mqtt/*/set` and `zigbee2mqtt/*/set/+`, which match any depth |
| ESPHome over MQTT (topic prefix `kitchen-node`) | `kitchen-node/#` |
| Tasmota (default full topic `%prefix%/%topic%/`) | `cmnd/#` |

Check the warnings after a Resync: each refused topic is named there.

### Commands and Resync

A command fails, with nothing published, when the device has no discovery record or no command topic for it,
when it resolves to nothing the device can do, or when its command template is refused.

The broker connection publishes a retained `online` birth on `<DiscoveryPrefix>/status` when it opens and
leaves a retained `offline` as its last will on the same topic. Only the replica holding the connection
publishes them, and a new holder publishes `online` again. Resync re-publishes the birth, which makes producers
that follow the birth convention re-send their configs. On a broker shared with Home Assistant this is Home
Assistant's own status topic: each Reeve birth makes the producers re-send their configs, and when Reeve's
connection drops its retained `offline` replaces Home Assistant's retained status.

## Bridging Home Assistant

Entities that Home Assistant itself controls reach Reeve through an add-on that publishes them in this format, such
as the custom integration
[MQTT Discovery Statestream](https://github.com/RogerSelwyn/mqtt_discoverystream_ha). In its configuration:

- Set `discovery_topic` to a prefix of its own, for example `reeve`, and enter the same prefix in
  `DiscoveryPrefix`. Under `homeassistant`, Home Assistant would discover its own entities again.
- Set `local_status` to `topic: homeassistant`. Home Assistant's MQTT last will goes to `homeassistant/status` by
  default, so the devices go offline when Home Assistant crashes, not only when it stops cleanly.
- Set `publish_attributes` to `true`; positions, setpoints and modes are read from those topics.

That last will is not retained by default. When the instance reconnects while Home Assistant is down after a crash,
the devices show as online until Home Assistant is back.

A thermostat's low and high setpoints are read-only, since the add-on names no command topics for them. After Home
Assistant restarts, a fan can show one speed step too low until its speed changes, because the add-on rounds the
step down.

## Health

| State | When |
|---|---|
| NotConfigured | `Host` is empty or not a bare address |
| Unknown | `Not started.` or `Waiting for the ingest lease.` |
| Healthy | `Connected to <host>:<port>.` on the replica holding the broker connection, or `Standby: …` on every other replica |
| Degraded | `Connecting to MQTT broker <host>:<port>.` while the connection is down or cannot be established; `The MQTT broker <host>:<port> refuses the login. Check the user name and password.`; `The MQTT broker <host>:<port> does not accept MQTT …`; `Connected to <host>:<port>, but the broker refuses <n> subscription(s) …`; `<n> device(s) were renumbered by another writer of the channel map …` (restart the instance); `<n> device(s) wait for their channel numbers to be saved; …`; the lease could not be checked; `The ingest lease loop failed (…); retrying.` |
| Unhealthy | `Could not connect to the MQTT broker <host>:<port>: …` when the backend refused to create the connection, or the stored channel map could not be read |

While the broker cannot be reached, the devices of the instance are offline. They return with the broker, except those
that their own availability topic reports offline.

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
  discovery prefix is not subscribed to. A command topic is used only as
  [Allowed command topics](#allowed-command-topics) describes. `DiscoveryPrefix` itself cannot hold `+` or `#` or start with `$`.
  The plugin unsubscribes from a topic once no component reads it any more.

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
| No devices appear, health `Connected to …` | `DiscoveryPrefix` does not match what the devices publish, or discovery is off on the devices. Run Resync to ask them to re-send. |
| A control is read-only, and the log says a command topic `matches no pattern of AllowedCommandTopics` | Add a pattern for that topic to `AllowedCommandTopics`, or leave it out on purpose. |
| NotConfigured: `AllowedCommandTopics: …` | A pattern is malformed: `+` and `#` must each fill a whole level, and `#` only the last one. |
| A value never updates, and the log names a template | The component uses a template outside the supported grammar. Change it on the device if you can. |
| A device appears only after up to 30 s | Its configs are still arriving; it is published when they settle or after `RetainedConfigSettleMaximumSeconds`. |
| A command fails with `No Home Assistant discovery record with command topics for '…'` | The device is not registered yet, typically right after a failover while the retained configs settle. Send it again once the device appears. If health is Degraded with `… renumbered by another writer of the channel map …`, the device is refused; see that row. |
| A device that no longer exists on the broker stays in Reeve | It was removed while Reeve was not connected to the broker or was just taking over, and the broker keeps nothing that tells of it. Delete the device in Reeve. |
| Degraded: `<n> device(s) were renumbered by another writer of the channel map …` | Another replica saved the channel map after this one read it, for example a late save by the previous lease holder, and moved channels of a device this replica had already built. Its commands fail, it keeps its last state, and the log names it. Restart the instance; the devices are rebuilt from the saved numbers, so a moved channel takes its saved number. A device deleted on the broker in the meantime stays in Reeve; delete it there. |
| A command fails with "No replica ran the call" or "may have run" | See [replicas](../../docs/operations/configuration.md#replicas). |

## How it works

Connection ownership, settling, channel-number storage and reported keys are described on the
[reference page](../../docs/reference/ha-mqtt-discovery.md).
