# Zigbee2MQTT internals

Configuration, devices and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.Zigbee2Mqtt/README.md).
The connection model this plugin shares with Home Assistant MQTT discovery, including how commands and Resync
reach the lease holder, is in [MQTT plugins](../architecture/mqtt-plugins.md).

## Connection model

| Step | Behaviour |
|---|---|
| Acquire | A replica without the lease tries every 10 s. |
| Hold | The holder watches the lease's `Lost` signal and probes it every 10 s; a failed probe counts as lost. Each probe also runs the removal check for devices missing past the grace period. |
| Lease lost | The holder closes the connection and forgets the registry, the latest `bridge/devices` snapshot and the missing-device timers. |

Redescribe answers `NotOwner` on a follower. A new holder rebuilds its registry from the retained
`bridge/devices`, so canonical commands fail until that arrives.

## Topics

The holder subscribes, all as broadcast subscriptions at QoS 1:

| Topic | Use |
|---|---|
| `<prefix>/bridge/state` | Bridge health. A bare `online`/`offline` string (Zigbee2MQTT's older form) and the JSON object `{"state":"online"}` are both read. Anything but `online` makes the holder Unhealthy and the devices offline until it is `online` again. |
| `<prefix>/bridge/devices` | Discovery. Read as an array, or as an object with a `devices` array. |
| `<prefix>/bridge/event` | `device_leave` starts the removal timer; `device_joined` and `device_announce` clear it. |
| `<prefix>/bridge/response/device/remove` | A response with `status: ok` removes the device at once. |
| `<prefix>/+` and `<prefix>/+/availability` | State and availability of devices whose friendly name has no `/`. |
| `<prefix>/<name>` and `<prefix>/<name>/availability` | Added per friendly name that contains `/`, and dropped when the name leaves the snapshot. |

Other `bridge/…` topics and topics ending in `/set` or `/get` are ignored. A state topic is matched against
the known friendly names first, so a nested name and its trailing `/availability` route correctly; before the
first snapshot, a single-level topic is reported under its friendly name. An empty availability payload
clears what the topic said before. Any other availability payload is online
when it is `online`, as a bare string or as the `state` of a JSON object.

## Commands

A canonical command is looked up in the registry by IEEE address, translated to the device's own keys and
published to `<prefix>/<IEEE address>/set`. Friendly names are kept as separate aliases, so a friendly name
cannot shadow or remove an IEEE address. A raw command, a vendor payload handed over as is, skips the registry
and is published unchanged to `<prefix>/<source id>/set`. Every command goes out at QoS 1, never retained, with
the configured message expiry; `+` and `#` are stripped from the topic.

## Discovery

A `bridge/devices` element is fingerprinted (IEEE address, friendly name, type, definition, software build id,
network address) and announced to the host only when the fingerprint changes. A `bridge/state` of `online`,
a new connection and Resync clear the fingerprints, so the next snapshot is announced in full. Redescribe
returns the latest parsed description for the IEEE address from the last accepted snapshot, `Unreachable`
when the snapshot does not hold it, and `NotSupported` before the first snapshot.

### Classification order

Classification walks the flattened `exposes` list through an ordered chain, and the first match wins:

Light, Climate, Vacuum, Valve, Cover, Siren, Lock, Fan, WaterHeater, Humidifier, MediaPlayer, SmokeCo,
GasDetector, Outlet, Switch, Sensor, AlarmControlPanel, SceneController, then Unknown.

The order is part of the behaviour, because later arms rely on earlier ones having taken their devices:

- Vacuum is recognised by the lifecycle vocabulary in a state expose's values, which a switch's ON/OFF or a
  valve's OPEN/CLOSE never carries, so it comes before Valve, Switch and Sensor.
- Valve comes before Cover, so a valve that reports a position is not read as a cover. Cover requires
  `position` without `local_temperature`.
- Siren (a simple alarm binary or the warning composite) comes before Lock, Fan and Switch.
- WaterHeater requires a controllable `temperature`, a `state` and an `away_mode`, `operation_mode` or
  controllable `mode`, and is refused for real thermostats and humidity devices.
- MediaPlayer comes before SmokeCo.
- Sensor catches devices with only `co2`, `voc` or `water_leak`; gas goes to GasDetector.
- AlarmControlPanel comes before SceneController, because keypads also emit an `action` enum.
- SceneController (action only) comes last, so a device with both state and action is classified by its state.

## State mapping

- Numeric ranges come from an expose's `value_min`, `value_max` and `value_step`. Brightness state and
  commands always use Zigbee2MQTT's fixed 0–254 scale; the expose's `value_min`/`value_max` only set the
  percent range the descriptor declares.
- A light's colour is the `color_xy` or `color_hs` composite, recognised by its `name`; both use the property
  `color`. The state's `color` object is reported as RGB plus hue/saturation when `color_mode` is `hs` or no
  `x`/`y` is present, otherwise plus `x`/`y`; an object that already has `r`/`g`/`b` is taken as RGB.
- A thermostat declares dual setpoints only when it advertises `occupied_cooling_setpoint`; a heat-only TRV
  leaves both empty.
- A siren's warning level is a percent (low 25, medium 50, high 75, very_high 100) and is bucketed to the
  nearest level on write; its on/off state is `mode != stop`.
- An enum value with no canonical token is left out of the descriptor, and an unrecognised value in a state
  message reads as absent.
- `last_seen` is passed as the reading's source time; a malformed value never drops the state message. After a
  command the bridge may republish a state with the previous `last_seen`, so a changed value can be stored
  under that earlier time.
- A scene controller's state message is never parsed as state. A live `action` becomes a device event that
  carries the raw payload and the `last_seen` time, so two presses are told apart.
- The plugin names no `ReportedKeys`, because every bridge message is the device's whole merged state. Two
  equal consecutive energy deltas are therefore stored as one.

### Multi-gang channels

A gang is an expose named `state` whose property is `state` or `state_<endpoint>`. The 1-based channel index
is a persisted binding key (see [plugin conventions](../architecture/plugin-conventions.md)), so the order is
fixed:

1. `state` and `state_l<n>` properties, in ordinal order.
2. Other endpoints ending in digits, grouped by their prefix and ordered numerically.
3. Positional endpoints in the fixed order `top_left`, `top`, `top_right`, `left`, `center_left`, `center`,
   `center_right`, `right`, `bottom_left`, `bottom`, `bottom_right`, `up`, `down`.
4. Anything else, alphabetically.

Removing a middle gang shifts the later indices; the stable channel source id lets the host see the change.
Zigbee2MQTT gives every gang the same label, so a label shared by several gangs gets the index appended; a
single gang keeps its label.
