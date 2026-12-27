# Meross internals

Configuration, devices and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.Meross/README.md).

## Connection model

Only one replica talks to a device: the one holding the connection-ownership lease on the instance's `Host`, as
written in the configuration. The other replicas retry the acquire every 45 s plus up to 45 s of jitter. On a
single-replica host the plugin always polls.

The holder probes the lease before every poll; a probe that throws counts as lost. Losing the lease stops the
polling without marking the devices offline, since the new holder publishes them. A command or a resync on a replica
without the lease is forwarded to the holder and is never retried.

HTTP to the device is connectionless: every message is its own `POST`. A failed poll marks every device of the
instance offline, releases the lease and retries after 5 s, doubling up to 320 s. A rejected key, a device that
requires encryption and a device with no supported function are retried every 5 minutes.

## Protocol

Every message is a JSON object with a `header` and a `payload`, posted to `http://<Host>/config`. The header names
the `namespace`, the `method` (`GET` or `SET`), a random 32-digit `messageId`, the `timestamp` in seconds, and
`sign`: the MD5 digest, in lower-case hex, of the message id, the device key and the timestamp written one after
another. The device answers with `GETACK` or `SETACK` in the same namespace, or with `ERROR` and a code; code 5001
means the signature, and so the key, was wrong. The plugin does not check the signature of an answer.

An answer is refused when it is not complete JSON, has no header, or names another namespace or method than the
request. A device has a small reply buffer and cuts a longer answer off, so the subdevices of a hub are asked for
four at a time.

On start, and again after every failure, the plugin asks for `Appliance.System.Ability`, which a device that
requires encryption still answers in the clear, and refuses the device when the list holds
`Appliance.Encrypt.ECDHE`. Each poll then asks:

| Message | When | Carries |
|---|---|---|
| `Appliance.System.All` | every poll | the model, firmware and uuid, and the digest: every channel's on or off, the light, the garage doors, the thermostat and the hub's subdevice list |
| `Appliance.Control.Electricity` | every poll, on a metering plug | power in mW, voltage in tenths of a volt, current in mA |
| `Appliance.Control.ConsumptionX` | at most once a minute, on a metering plug | the energy of each of the last days in Wh |
| `Appliance.RollerShutter.State` and `.Position` | every poll, on a roller shutter | idle, opening or closing, and the position |
| `Appliance.Hub.Mts100.All` | every poll, four valves per message | each valve's on or off, mode and temperatures |
| `Appliance.Hub.Sensor.All` | every poll, four sensors per message | each sensor's readings |
| `Appliance.Hub.Battery` | at most once a minute, on a hub with subdevices | each subdevice's battery level |

A device that answers one of the optional messages with an error code keeps working, and the values that message
carries are reported as absent. Firmware from before the digest reports its state under `control` instead of
`digest`, and switches with `Appliance.Control.Toggle` instead of `Appliance.Control.ToggleX`; both are handled.

The devices of an instance are derived again from every `Appliance.System.All`, and announced again when the set or
a description changes.

## Commands

A command is translated completely before its first message is sent, so a command with a value the device does not
accept sends nothing. After the last message the plugin polls once and publishes the result.

| Canonical key | Message |
|---|---|
| `outlet.channels[n].isOn`, `switch.channels[n].isOn` | `Appliance.Control.ToggleX` with the device's channel, or `Appliance.Control.Toggle` on old firmware |
| `light.isOn` | `Appliance.Control.ToggleX`, or `onoff` in `Appliance.Control.Light` on a light without it |
| `light.brightness`, `light.colorTemperature`, `light.color` | one `Appliance.Control.Light` that restates the light's current colour or temperature and brightness and sets `capacity` to the mode asked for (1 colour, 2 temperature, 4 brightness) |
| `cover.state`, `cover.position` on a garage door | `Appliance.GarageDoor.State` with `open` 1 or 0; only open, close, 100 and 0 are accepted |
| `cover.state`, `cover.position` on a roller shutter | `Appliance.RollerShutter.Position` with 100, 0, the position, or -1 for stop |
| `climate.mode`, `climate.targetTemperature`, `climate.preset` on a thermostat | one `Appliance.Control.Thermostat.Mode` entry: `onoff`, and `mode` 4 with `manualTemp` for a temperature, or the preset's `mode` with `onoff` 1 |
| the same on a radiator valve | `Appliance.Hub.Mts100.Mode` (`state` 0 for a temperature, or the preset), `Appliance.Hub.Mts100.Temperature` (`custom`) and `Appliance.Hub.ToggleX`, in that order |

## State mapping

| Canonical | Source |
|---|---|
| Colour temperature | the light's `temperature` 1–100, spread evenly over 2700–6500 K |
| Colour and colour temperature | reported only for the mode the light is in: colour when its `capacity` has 1, otherwise temperature when it has 2 |
| Energy | `value` of the `ConsumptionX` entry with the latest `time` |
| Cover state of a roller shutter | `opening` and `closing` while it moves; at rest `close` at position 0 and `open` above it; no value while the position is unknown (-1) |
| Temperatures | tenths of a degree Celsius |
| Climate mode | `heat` when `onoff` is 1, otherwise `system_off` |
| Running state | `heat` when the device is on and reports that it heats (`state` 1 on a thermostat, `heating` 1 on a valve), otherwise `idle` |
| Thermostat preset | `mode` 0 `comfort`, 1 `sleep`, 2 `eco`, 4 `manual`; 3 (schedule) has no value |
| Valve preset | `state` 0 `manual`, 1 `comfort`, 2 `eco`, 4 `away`; 3 (schedule) has no value |
| Smoke alarm | `status` 170 normal; 23 test; 24–27 alarm (`critical`), with smoke for 25 and 27; 17–22 fault (`warning`); 20–22, 26 and 27 muted; any other status leaves the fields without a value |
| Online, for a subdevice | `status` 1 in the hub's subdevice list |
| Battery | the hub's value when it is 0–100 |

The source time of a state is the time the answer was received. Only the lease holder polls, so one replica passes
it. A polled state reports no keys in `ReportedKeys`.

## Verification

No real device was used. The tests run the plugin against a simulator in the test project that answers with the
recorded answers of real devices, taken from the traces that
[meross_lan](https://github.com/krahabb/meross_lan) ships for its own emulator: `mss210`, `mss310`, `mss310r`,
`msl320cpr`, `msl450`, `msg100`, `msg200`, `mrs100`, `mts200`, `mts200b`, `msh300` with `ms100` and `mts100v3`,
`msh300hk` with `ms200`, `mts150` and `gs559`, and for the refusals `mss110` (encrypted), `em06` and `mts960`. The
simulator checks the signature of every message with code of its own and applies each `SET` to its state. The tests
also compare the questions and commands the plugin sends with those the traces recorded as answered by the real
device.

What this cannot show: timing and buffer limits of real firmware, a power strip (its channels are built from a
changed recording), the remaining statuses of the smoke alarm, and firmware the traces do not cover.
