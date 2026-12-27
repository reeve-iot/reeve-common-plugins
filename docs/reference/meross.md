# Meross internals

Configuration, devices and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.Meross/README.md).

## Connection model

Only one replica talks to a device: the one holding the connection-ownership lease on the instance's `Host`, as
written in the configuration. The other replicas retry the acquire every 45 s plus up to 45 s of jitter. On a
single-replica host the plugin always polls.

The holder probes the lease before every poll; a probe that throws counts as lost. Losing the lease stops the
polling without marking the devices offline, since the new holder publishes them. A command or a resync on a replica
without the lease is forwarded to the holder and is never retried.

HTTP to the device is connectionless: every message is its own `POST`. After one failed poll the
holder keeps the lease and asks again after 5 s, because these devices miss an answer now and then. A second failure in
a row marks every device of the instance offline and releases the lease; the retries double up to 320 s. A rejected key,
a device that requires encryption, a device with no supported function and a device with another uuid than the one
announced since the start mark the devices offline at once and are retried every 5 minutes.

A stop cancels the request in flight, including a command's, and releases the lease. A command that was cancelled or not
answered in time fails with a message that says it may have been carried out.

## Protocol

Every message is a JSON object with a `header` and a `payload`, posted to `http://<Host>/config`. The header names
the `namespace`, the `method` (`GET` or `SET`), a random 32-digit `messageId`, the `timestamp` in seconds, and
`sign`: the MD5 digest, in lower-case hex, of the message id, the device key and the timestamp written one after
another. The device answers with `GETACK` or `SETACK` in the same namespace, or with `ERROR` and a code; code 5001
means the signature, and so the key, was wrong. The plugin does not check the signature of an answer. It does check
the sender: `from` (or `uuid`) in the header names the device, and an answer of another device than the one
announced is refused, so nothing it reports is published.

An answer is refused when it is not complete JSON, has no header, or names another namespace or method than the
request. A device has a small reply buffer and cuts a longer answer off, so the subdevices of a hub are asked for
four at a time.

On start, and again after it gave up the lease, the plugin asks for `Appliance.System.Ability`, which a device that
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

A hub's subdevice whose `status` is not 1 is reported unavailable and no state is published for it. The hub may leave
the kind out of the entry of a subdevice it has lost contact with; the plugin then uses the kind it saw before. A
subdevice that the hub lists twice is one device, taken from the entry that is online. A subdevice of a kind the plugin
does not support is only counted.

A device that answers one of the optional messages with an error code keeps working, and the values that message
carries are reported as absent. Firmware from before the digest reports its state under `control` instead of
`digest`, and switches with `Appliance.Control.Toggle` instead of `Appliance.Control.ToggleX`; both are handled.

The devices of an instance are derived again from every `Appliance.System.All`, and announced again when the set or
a description changes.

## Commands

Before a command the plugin asks for `Appliance.System.All` and compares the uuid, and sends nothing when another
device has taken over the address: the devices of one account share the key, so it would accept the command. The
answer to each command message is checked the same way, for an address that moves in between.

The command is then translated completely before its first message is sent, so a command with a value the device
does not accept sends nothing. The parts of the device, the modes and range of a thermostat and the online state of
a subdevice come from that reading; the range of a valve comes from the last poll. A command for a subdevice that is
offline is refused. When the reading differs from what was announced, the device is announced again.

A failure before the first message is reported as not sent, and an error code in answer to it, a rejected key
included, as not carried out. Any later failure is reported as a timeout that says what may have been carried out.
After the last message the plugin polls once and publishes the result.

The check costs one more message per command. A device that answers it and then not the command holds the command
for up to two timeouts of 10 s. A sender in another form than `uuid` or `/appliance/<uuid>/publish` is not compared;
the uuid inside `Appliance.System.All` always is.

| Canonical key | Message |
|---|---|
| `outlet.channels[n].isOn`, `switch.channels[n].isOn` | `Appliance.Control.ToggleX` with the device's channel, or `Appliance.Control.Toggle` on old firmware |
| `light.isOn` | `Appliance.Control.ToggleX`, or `onoff` in `Appliance.Control.Light` on a light whose channel is not in the digest's `togglex` |
| `light.brightness`, `light.colorTemperature`, `light.color` | one `Appliance.Control.Light` that restates the light's current colour or temperature and brightness and sets `capacity` to what is changed: 5 for a colour, 6 for a temperature, 4 for the brightness alone, after which the light keeps its mode |
| `cover.state`, `cover.position` on a garage door | `Appliance.GarageDoor.State` with `open` 1 or 0; only open, close, 100 and 0 are accepted |
| `cover.state`, `cover.position` on a roller shutter | `Appliance.RollerShutter.Position` with 100, 0, the position, or -1 for stop; on firmware below 6.6.6 only 100, 0 and -1 |
| `climate.mode`, `climate.targetTemperature`, `climate.preset` on a thermostat | one `Appliance.Control.Thermostat.Mode` entry: `onoff`, and `mode` 4 with `manualTemp` for a temperature, or the preset's `mode` with `onoff` 1 |
| the same on a radiator valve | `Appliance.Hub.Mts100.Mode` (`state` 0 for a temperature, or the preset), `Appliance.Hub.Mts100.Temperature` (`custom`) and `Appliance.Hub.ToggleX`, in that order |

## State mapping

| Canonical | Source |
|---|---|
| Colour temperature | the light's `temperature` 1–100, spread evenly over 2700–6500 K |
| Colour and colour temperature | reported only for the mode the light is in: colour when its `capacity` has 1, otherwise temperature when it has 2 |
| Energy | `value` of the `ConsumptionX` entry with the latest `time`; 0 when its `date` is before the device's current date, which comes from `timestamp` and `timeRule` in `Appliance.System.All` |
| Cover state of a roller shutter | `opening` and `closing` while it moves; at rest `close` at position 0 and `open` above it; no value while the position is unknown (-1) |
| Temperatures | tenths of a degree Celsius |
| Climate mode | `system_off` when `onoff` is 0; otherwise `cool` on a thermostat whose `summerMode` in the digest is 2, and `heat` on every other. The modes offered follow, and are announced again when the summer mode changes |
| Running state | `idle` when the device is off; otherwise `heat` (`cool` in summer mode) or `idle` from `state` on a thermostat and `heating` on a valve, and no value when it is missing. An `mts150` always reports `heating` 0, so its motor decides: `heat` when `motorCurLocation` in the subdevice list is above 0, no value while `motorTotalPath` is 0 |
| Thermostat preset | `mode` 0 `comfort`, 1 `sleep`, 2 `eco`, 4 `manual`; 3 (schedule) has no value |
| Valve preset | `state` 0 `manual`, 1 `comfort`, 2 `eco`, 4 `away`; 3 (schedule) has no value |
| Smoke alarm | `status` 170 normal; 23 test; 24–27 alarm (`critical`), with smoke for 25 and 27; 17–22 fault (`warning`); 20–22, 26 and 27 muted; any other status leaves the fields without a value |
| Battery | the hub's value when it is 0–100 |

The source time of a state is the time the answer was received. Only the lease holder polls, so one replica passes
it. A polled state reports no keys in `ReportedKeys`.

## Verification

No real device was used. The tests run the plugin against a simulator in the test project that answers with the recorded
answers of real devices, taken from the traces that [meross_lan](https://github.com/krahabb/meross_lan) ships for its
own emulator: `mss210`, `mss310`, `mss310r`, `msl320cpr`, `msl450`, `msg100`, `msg200`, `mrs100` with old and new
firmware, `mts200`, `mts200b`, `msh300` with `ms100` and `mts100v3`, `msh300hk` with `ms200`, `mts150` and `gs559`, and
for the refusals `mss110` (encrypted), `em06` and `mts960`. The simulator checks the signature of every message with
code of its own and applies each `SET` to its state; a garage door and a shutter report the old position until their
movement ends, as in the traces. The tests also compare the questions and commands the plugin sends with those the
traces recorded as answered by the real device.

No subdevice was offline in the traces of a supported kind, so what a hub answers for one is taken from `meross_lan`'s
source.

What this cannot show: timing and buffer limits of real firmware, a power strip (its channels are built from a
changed recording), the remaining statuses of the smoke alarm, and firmware the traces do not cover.
