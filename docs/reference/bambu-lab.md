# Bambu Lab internals

Configuration, device fields and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.BambuLab/README.md).

## Connection model

Only one replica connects to a printer: the one holding the connection-ownership lease on `bambu:<serial>`. The
other replicas retry the acquire every 15 s plus up to 7.5 s of jitter and report Healthy. On a single-replica host
the plugin always connects.

The leader probes the lease every 15 s; a probe that throws counts as lost. Losing the lease closes the connection
and stops publishing without marking the devices offline, since the new owner publishes them. When a connection drops,
the lease is probed before anything is marked offline, for the same reason. Stop closes the
connection and releases the lease.

Connecting, logging in and subscribing together may take 15 s. The lease is probed on the same interval while
connecting and between attempts, so a replica that lost it steps down then too.

A dropped connection, or a printer that sends no report for 5 minutes, marks every device offline and reconnects
with exponential backoff from 2 s, capped at 40 s plus up to 50 % jitter. A refused access code, a serial number in
the version answer that is not the configured one, a certificate other than the configured one and an unsupported
device are retried at the cap only, because nothing changes until the configuration does. The lease is kept while
reconnecting.

A new holder does not know what an earlier one announced, so it treats every `sourceId` this plugin can have as
possibly online: the printer, the light, the fans, the camera and each AMS id. When it cannot connect it marks them all
offline, and with the first state it marks those offline that the printer does not have.

A state that the host refuses is published again after 2 s, and the instance is Degraded until it is taken. The
printer connection stays open meanwhile.

A command on a replica without the connection is forwarded to the holder, and so is a resync. A resync asked for while
the printer is away is carried out with the first state after the reconnect.

## Protocol

The printer is an MQTT 3.1.1 broker over TLS 1.2 on port 8883. The plugin logs in as `bblp` with the access code,
subscribes to `device/<serial>/report` and publishes to `device/<serial>/request` at QoS 0. After connecting it
sends `get_version`, for the model and firmware, and `pushall` once, for the full state. While the firmware is unknown,
as on a printer that is still starting, `get_version` is repeated with each lease probe. It sends no further `pushall`; a resync publishes again from the state the plugin holds.

Trust is one pinned certificate. The validation callback compares the SHA-256 fingerprint of the certificate the
printer presents with the configured one and ignores the chain and the name. Without a configured fingerprint the
plugin performs a TLS handshake only, reports the fingerprint in its health and closes the connection before MQTT
starts, so the access code never leaves the host. The plugin ships no Bambu Lab certificate.

The X1 family repeats its full state about every second. The P1 and A1 families send only what changed. The plugin
therefore keeps one merged copy of the `print` object per connection: objects are merged member by member, arrays
of objects that carry an `id` or a `node` are merged element by element, and anything else is replaced. A tray whose
`state` says it holds no spool, or that arrives with nothing but its `id`, loses everything but those two fields, so a
later spool does not show the old one. The copy is
dropped with the connection, so an AMS that was unplugged disappears at the next reconnect.

## State mapping

The first state is published once the printer has sent a full report (`push_status` with `msg` 0 or without `msg`) and
its version; a partial report alone would announce the printer without most of its parts. A printer that never answers
`get_version` is published after 10 s without a model. One that sends no full report within a minute is reported and
connected again. Each later report is merged, and a device is
published again only when its canonical state differs from the last one published. Publishing is limited to once
every 2 s, so a burst of reports becomes one update. Readings are stamped with the time they were received, which
is safe because only the lease holder hears them.

Printer model, in order: a known `product_name` in the version answer, then the hardware and project names of the
`AP0x` board. The model decides only what the reports cannot: the A1 family reports auxiliary and chamber fan
speeds without having the fans, and the P1 and A1 families report a chamber temperature without a sensor.

Newer firmware reports temperatures packed in the `device` block, the current value in the low 16 bits and the
target in the high 16 bits, and fan speeds as percentages in `device.airduct.parts`. Where a printer sends both the
packed and the older fields, the packed ones win. An older fan speed is a step from 0 to 15, published as the
10 % setting it serves.

The nozzle comes from entry 0 of `device.nozzle.info` where the printer sends that list, and from `nozzle_type` and
`nozzle_diameter` otherwise, because the older fields keep a default on newer printers. A tray with a `state` holds a
spool when the state is 3, or above that when bits `0x01` and `0x08` are set. The low four bits of a unit's `info` tell
the AMS 3H (6) and AMS 3P (7) apart from the numbered units.

A printer wants signed commands when bit `0x20000000` of `fun` is set, or, on firmware that leaves `fun` empty,
bit `0x10` of `flag3`. The plugin then declares every control read-only and refuses commands before sending.

A value that is missing or unreadable is published as no value, never as zero, and an unknown print state or stage
leaves its capability without a value.

## Commands

| Canonical value | Request |
|---|---|
| `appliance.command` `pause`, `resume`, `stop` | `print` command `pause`, `resume`, `stop` |
| `appliance.mode` | `print` command `print_speed` with the level 1–4 |
| `appliance.channels[0].targetTemperature` | `gcode_line` `M104 S<°C>` |
| `appliance.channels[1].targetTemperature` | `gcode_line` `M140 S<°C>` |
| `fan.percent`, `fan.isOn` | `gcode_line` `M106 P1`, `P2` or `P3` with `S` 0–255, the speed rounded to 10 % |
| `light.isOn` | `system` command `ledctrl` for `chamber_light`, and `chamber_light2` where reported |

Every value of a command is translated before the first request is sent, so a command with a value the printer
cannot take sends nothing. The answer to a request carries the same
`sequence_id` and a `result`. The plugin waits up to 3 s for it: a `result` that starts with `fail` fails the command
with the `reason`, a connection that closes first makes it a `TimeoutException`, and silence counts as sent. The
recordings of ha-bambulab hold no answers to commands, and that integration does not wait for any.

## Camera

`GetPlaneIngestAsync` answers for the camera's `sourceId` with a pull address built from the configured host and
the port and path of the reported `ipcam.rtsp_url`. A follower has no report and answers with the printer's fixed
port 322 and path `/streaming/live/1`; the host asks only for a camera the leader declared.

## Sources

The printer model, print stage, nozzle and report field tables, the rules that read them and the request formats follow
[ha-bambulab](https://github.com/greghesp/ha-bambulab) (MIT), which is declared in the plugin's third-party notices.
The MQTT connection, the state merge and the canonical mapping are written for this plugin. The tests replay printer
reports recorded by that project, cut down to the fields the plugin reads.
