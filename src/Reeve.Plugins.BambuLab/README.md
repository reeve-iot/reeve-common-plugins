# Bambu Lab

Connects to a Bambu Lab 3D printer over the MQTT interface it serves on the local network and publishes it in
Reeve: the print with its state, stage, remaining time, progress and layers, the nozzle, bed and chamber
temperatures, the fans, the chamber light, each filament system (AMS) with its humidity, temperature and trays, and
the camera of a printer that has an RTSP stream. On a printer in Developer Mode it also pauses, resumes and stops a
print and sets the speed, the nozzle and bed temperatures, the fans and the light.

The plugin talks to the printer only. It never contacts the Bambu Lab cloud. One instance is one printer.

## Requirements

- A Bambu Lab printer that every Reeve backend replica reaches on TCP port 8883, since any replica may become the
  one that connects.
- The printer's serial number and its LAN access code, both shown on the printer's screen.
- For control: **LAN Only Mode** and **Developer Mode** turned on at the printer. Without Developer Mode current
  firmware accepts only commands signed by Bambu Lab's own software, and the plugin is then read-only.
- For the camera: a printer that serves an RTSP stream (the X1, P2S, H2 and X2 families and newer) with **LAN Mode
  Liveview** turned on, and a Reeve host with the media plane enabled. The A1 and P1 families send pictures over a
  protocol of their own that the media plane does not read, so they get no camera.
- A Reeve host with Reeve SDK 1.17.2 support.

## Installation

Install **Bambu Lab** from the plugin marketplace in Reeve, where the official index lists it, then add an instance
under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/bambu-lab`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `Host` | Text | yes | | Host name or IP address of the printer, without a scheme, a port or a path. An IPv4 address is four plain decimal numbers; an IPv6 address carries no zone. Multicast, broadcast and unspecified addresses are refused. |
| `Serial` | Text | yes | | The printer's serial number, 8 to 32 letters and digits. |
| `AccessCode` | Password | yes | | The LAN access code. The printer makes a new one when its LAN access is reset. |
| `CertificateSha256` | Text | no | | SHA-256 fingerprint of the printer's TLS certificate, 64 hexadecimal digits with or without colons. |
| `Name` | Text | no | `Bambu Lab <serial>` | Name of the printer in Reeve. The other devices are named after it. |
| `Port` | Integer | no | `8883` | TCP port of the printer's MQTT interface, 1–65535. |

Invalid configuration makes the instance NotConfigured with a message naming the field; starting it never fails.

### The certificate fingerprint

The printer's certificate is issued by Bambu Lab's own certificate authority, which no system trusts, so the plugin
trusts one certificate: the one whose fingerprint you enter. Add the instance without a fingerprint first. The
plugin then opens a TLS connection without logging in, and its health reports the fingerprint the printer presents.
Check that the address is your printer, copy the fingerprint into `CertificateSha256` and save. From then on the
plugin sends the access code only to a printer that presents that certificate.

The first fingerprint is taken on trust: it proves that later connections reach the same device, not that the first
one was the printer. To check it, read the fingerprint from another computer, best one next to the printer, and
compare:

```bash
openssl s_client -connect <printer>:8883 </dev/null 2>/dev/null | openssl x509 -noout -fingerprint -sha256
```

When the printer presents another certificate, the plugin closes the connection before it sends the access code, marks
the devices offline and turns NotConfigured, with the new fingerprint in the message. It never accepts a new
certificate by itself. It tries again about once a minute, so a printer that presents the old certificate again
reconnects without a change.

## Permissions

None. The plugin opens a raw MQTT connection over TLS, which is not subject to the host's outbound HTTP host list.
The camera stream is pulled by the media plane, not by the plugin.

## Devices and capabilities

Every device is declared from what the printer reports, and described again when that changes.

| Device | `sourceId` | Type |
|---|---|---|
| The printer | `bambu:<serial>` | Appliance |
| Chamber light | `bambu:<serial>:chamber-light` | Light |
| Part cooling, auxiliary and chamber fan | `bambu:<serial>:fan:part-cooling`, `…:fan:auxiliary`, `…:fan:chamber` | Fan |
| Each filament system | `bambu:<serial>:ams:<id>` | Sensor |
| Camera | `bambu:<serial>:camera` | Camera |

### The printer

| Capability | Source | Notes |
|---|---|---|
| `appliance.operationalState` | `gcode_state` | `running` for RUNNING, PREPARE, SLICING and INIT; `paused` for PAUSE; `stopped` for IDLE, FINISH and FAILED |
| `appliance.command` | | `pause`, `resume`, `stop`. A print is started from the slicer or the printer, so there is no `start` |
| `appliance.mode` | `spd_lvl` | the speed: `silent`, `standard`, `sport`, `ludicrous`; writable |
| `appliance.phase` | `stg_cur` | the stage of the print, such as `printing`, `auto_bed_leveling` or `changing_filament`; no value when idle |
| `appliance.remainingTime` (s) | `mc_remaining_time` | at most 72 hours, the limit of the capability |
| `appliance.error` | `print_error` | the printer's error code, such as `0700_8006`; no value without an error |
| channel 0, Nozzle (right nozzle on a dual-nozzle printer) | | current and target temperature; the target is writable (0–300 °C) on a single-nozzle printer |
| channel 1, Bed | | current and target temperature; the target is writable (0–120 °C) |
| channel 2, Chamber | | current temperature, and the target where the printer reports one; read-only |
| channel 3, Left nozzle | | dual-nozzle printers only; read-only |

Temperatures are whole degrees, as the printer's own software shows them. The chamber channel exists on a printer
with a chamber sensor: the X1 family, and every printer that reports its temperatures in the newer `device` block.

Read-only vendor properties of the printer: `bambu.printStatus` (the printer's own state: `idle`, `init`, `prepare`,
`slicing`, `running`, `pause`, `finish`, `failed`), `bambu.progress` (%), `bambu.currentLayer`, `bambu.totalLayers`,
`bambu.jobName`, `bambu.hms` (the health messages as `HMS_xxxx_xxxx_xxxx_xxxx` codes, comma-separated),
`bambu.wifiSignal` (dBm), `bambu.model`, `bambu.firmware`, `bambu.nozzleDiameter` (mm) and `bambu.nozzleType`, such as
`hardened_steel` (both of the right nozzle on a dual-nozzle printer; no value while no tool is mounted on a
tool-changing printer).

A finished and a failed print both leave the printer `stopped`; `bambu.printStatus` tells them apart. The error and
health codes are looked up in Bambu Lab's wiki; the plugin carries no texts for them.

### Light and fans

The chamber light switches on and off; a printer with two chamber lights switches both. A fan reports its speed in
steps of 10 % and takes a speed in the same steps; switching it on without a speed runs it at 100 %. The auxiliary
and chamber fans are declared for every printer except the A1 family, which has none.

### Filament systems

Each AMS is a sensor with `humidity` (%) and `temperature` (°C) where the unit measures them. The vendor properties
are `bambu.humidityIndex` (the level from 1, dry, to 5, wet, as Bambu Lab's apps show it; the printer itself counts the
other way round) and, for each slot,
`bambu.tray<n>.material`, `bambu.tray<n>.color` (`#RRGGBB`) and `bambu.tray<n>.remaining` (%). An empty slot has no
values. A temperature of exactly 0 °C is what a unit without a sensor reports, and is read as no value. The units built
into the H3C and P3C (AMS 3H and AMS 3P) measure per zone, which the plugin does not read, so they report their slots
only.

### Camera

The camera is offered to Reeve's media plane as `rtsps://<Host>:322/streaming/live/1`, with the port and path the
printer reports, the user `bblp` and the access code. The plugin carries no picture itself. A printer with its
liveview turned off reports no stream and gets no camera.

## Not supported

- The Bambu Lab cloud, and with it printers that are not reachable on the local network.
- Starting a print, the print's file list and cover image, timelapses and firmware updates.
- The camera of the A1 and P1 families.
- Loading, unloading and drying filament, and setting what a tray holds.
- The chamber heater, the secondary auxiliary fan and the air-duct mode of newer printers.
- The R1 laser engraver. The plugin refuses it and says so in its health.

## Troubleshooting

| Health | Cause | What to do |
|---|---|---|
| NotConfigured, "presents a TLS certificate with the SHA-256 fingerprint …" | No fingerprint is configured yet | Check the address and enter the fingerprint |
| NotConfigured, "presented a certificate with the SHA-256 fingerprint …, not the configured one" | The printer was reset or replaced, or something else answers at the address | Enter the new fingerprint only if the printer is yours |
| NotConfigured, "refused the access code" | The access code is wrong or was renewed | Enter the code the printer's screen shows now |
| NotConfigured, "has the serial number …, not the configured …" | Another printer answers at the address | Correct the address or the serial number |
| Degraded, "refused the subscription to the reports of serial number …" | The serial number is not this printer's | Correct the serial number |
| Degraded, "sent no full state for serial number …" | The printer accepted the connection but does not answer for this serial number | Correct the serial number; if it is right, restart the printer |
| Degraded, "No connection to the printer at …" | The printer is off or unreachable | The plugin reconnects by itself; check power and network |
| Healthy, "Read-only: the printer accepts only signed commands…" | Developer Mode is off | Turn on LAN Only Mode and Developer Mode to control the printer |
| Healthy, "follower — another replica holds the printer connection" | Another backend replica is connected | Nothing; see [replicas](../../docs/operations/configuration.md#replicas) |

A command the printer cannot take is refused with a message that says so and that nothing was sent. After sending, the
plugin waits up to 3 s for the printer's answer:

- The printer refuses it: the command fails with the printer's reason.
- The connection closes first: the command is reported as unconfirmed, since it may have been carried out.
- No answer: the command counts as sent, because it is not known that every printer answers every command. The state the
  printer reports next shows whether it took effect.

A printer that loses power says nothing, so for up to about 45 s, until the connection is found dead, a command can
still count as sent.

How the plugin works inside is in [Bambu Lab internals](../../docs/reference/bambu-lab.md).
