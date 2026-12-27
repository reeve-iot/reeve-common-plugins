# Reolink

Adds a Reolink camera, doorbell or recorder (NVR or Home Hub) to Reeve over the device's local HTTP API. One instance
is one device. Every connected channel becomes a Camera device, and a camera with a siren also gets a Siren device.
The plugin hands each channel's RTSP address to Reeve's shared media plane, which pulls the stream and serves it to
viewers; the plugin itself never touches the video.

Compared with the [RTSP Camera](../Reeve.Plugins.RtspCamera/README.md) plugin, it finds the channels and their stream
addresses itself, reports the camera's own motion and detections without Frigate, and controls the camera's lights,
zoom, presets and siren.

## Requirements

- A Reeve host with Reeve SDK 1.16.0 support, with the media plane enabled:
  `cameras.mediaPlane.enabled` in the Helm chart, or the `media-plane` Compose profile together with
  `Cameras__MediaPlane__Enabled`. See the
  [media plane guide](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/operations/media-plane.md).
- A Reolink device whose HTTP or HTTPS port is enabled, under Network, Advanced, Port settings. Current firmware
  ships with HTTP off.
- RTSP enabled on the device, on the same settings page, and reachable from the media plane.
- An administrator account on the device. Another account may not be allowed to read the MAC address, which the plugin
  needs, or to change settings.

Battery cameras that connect only through the Reolink app, and devices without the HTTP API, are not supported. A
battery camera behind a Home Hub or recorder is asked only for what does not wake it, so its floodlight, zoom and
presets are not offered.

## Installation

Install **Reolink** from the plugin marketplace in Reeve, where the official index lists it, then add an instance
under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/reolink`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `Host` | Text | yes | — | The address of the device: a host name or IP address only, no `http://`, port or path. An IPv4 address is four numbers without leading zeros; short, octal and hexadecimal forms are refused, and so are multicast, broadcast and unspecified addresses. An IPv6 literal may be bracketed; a zone id (`%eth0`) is refused. |
| `Username` | Text | yes | `admin` | An account on the device. |
| `Password` | Password | yes | — | The password of that account, used exactly as typed. |
| `UseHttps` | Boolean | no | `false` | Talk to the device over HTTPS instead of HTTP. |
| `Port` | Text | no | 80, or 443 with HTTPS | The HTTP or HTTPS port of the device, 1–65535. |
| `CertificateSha256` | Text | no | — | With HTTPS: the SHA-256 fingerprint of the device's certificate, 64 hexadecimal digits; colons, dashes and spaces are ignored. Refused without `UseHttps`. |
| `RtspPort` | Text | no | 554 | The RTSP port the media plane pulls from, 1–65535. |
| `Stream` | Select | no | `main` | `main` for the full-resolution stream, `sub` for the lighter one. |

A Reolink device signs its own HTTPS certificate, and Reeve accepts such a certificate only by its fingerprint, so
HTTPS works only with `CertificateSha256` set. Read the fingerprint with
`openssl s_client -connect <address>:443 </dev/null | openssl x509 -noout -fingerprint -sha256`.

Invalid configuration makes the instance NotConfigured with a message naming each field at fault, and no device
appears. A message never repeats the password.

## Permissions

| Permission | Required | Used for |
|---|---|---|
| `http.outbound` | yes | The device's HTTP API, only to the host in the instance's own `Host` (any port). |

The picture needs no permission, since the media plane dials the stream. Without `http.outbound` the instance is
NotConfigured and names the missing grant.

## Devices and capabilities

Each channel that is connected becomes a Camera device with source id `reolink-<instanceId>-<mac>-ch<channel>`, named
after the channel. A camera or doorbell is a device with the single channel 0. A channel of a recorder that has no camera
connected gets no device until one connects.

| Capability | Key | When | Notes |
|---|---|---|---|
| Picture | — | always | pulled by the media plane from `rtsp://<Host>:<RtspPort>/Preview_<NN>_<Stream>` |
| Motion | `camera.motion` | the device answers its motion state | read-only |
| Night vision | `camera.nightVision` | the device reports a day and night mode | `auto`, `off` (colour), `on` (black and white) |
| Infrared lights | `camera.nightVisionIllumination` | the device advertises infrared lights | `auto`, `off` |
| Floodlight | `camera.light` | the device advertises a floodlight | on, off |
| Floodlight brightness | `camera.lightBrightness` | the floodlight reports a brightness | 0–100 % |
| Status light | `camera.statusLight` | the device advertises a status LED | on, off |
| Zoom | `camera.zoom` | the device reports a zoom range | 0–100 % of the lens range |
| Preset | `camera.ptzPreset` | at least one preset is saved on the camera | the saved preset names; write-only |

A camera that advertises a siren also gets a Siren device, `reolink-<instanceId>-<mac>-ch<channel>-siren`, named
`<channel name> siren`, with `siren.isOn`. Turning it on sounds the siren until it is turned off. The device does not
report whether its siren sounds, so the state is the last command this plugin sent. After a restart, or when another
replica takes the device over, the plugin publishes no siren state until the next command. The same holds after a
command the device did not confirm: Reeve then still shows the state from before it, although the siren may sound.

Settings are read once a minute. A setting changed in the Reolink app shows in Reeve within a minute, as does a new
preset, a renamed channel or a camera connected to a recorder. A value the device does not report is shown as
unknown, never as off or 0.

### Another device at the same address

An instance belongs to the device it found, known by its MAC address. The plugin checks the address after every login,
before it sends anything else. When another device answers, for example after a new camera took over the IP address,
the plugin sends it no command, reports the devices of the first one offline and becomes Degraded with
`another device answers at this address`. Correct `Host`, or save the configuration again to use the new device. The new
device gets devices of its own in Reeve; the old ones stay, with their history, until you delete them. The same happens
when Reeve restarts, or another replica takes over, after the swap; the plugin has then not met the old devices, so each
keeps its last state until somebody sends it a command or opens its picture, and reads offline from then on.

With several replicas, one that does not hold the device cannot check which device answers. After a swap it can hand out
the picture of the new device under an old camera, for as long as the address is not corrected or the old camera is not
deleted. Delete the old cameras after a swap.

A device can have different MAC addresses on its cable and on Wi-Fi, so moving it from one to the other can count as
another device. A recorder is one device: a camera swapped on a channel of a recorder keeps the devices of that channel.

### Events

The plugin asks the device for its detections every 2 seconds.

| Event | When |
|---|---|
| `camera.motionDetected` | every 2 seconds while the device reports motion. Reeve turns these into `camera.motionStarted` and `camera.motionStopped`. |
| `camera.objectDetected` | once when a detection starts, with the object class `person`, `vehicle`, `animal`, `face` or `package` |
| `camera.doorbellPressed` | once when the button of a doorbell is pressed |

A detection that is already going on when the plugin starts, or when a replica takes the device over, is not
reported. A detection shorter than 2 seconds can be missed. A reading the device fails for one camera makes that
camera's motion unknown until the next one; a detection that starts in between and still lasts is reported then.

## Health

| State | When |
|---|---|
| NotConfigured | the configuration is invalid, or `http.outbound` is not granted |
| Degraded | the device does not answer, refuses the login, or does not list its channels (`The device is not reachable: …`) |
| Degraded | an unexpected failure, such as Reeve refusing a device (`The plugin failed unexpectedly …`); the log has the reason |
| Degraded | RTSP is off on the device, or the device serves RTSP on another port than `RtspPort` |
| Degraded | another device answers at the address, or the device does not report its MAC address |
| Degraded | the device fails to read settings the plugin has never had (`… is shown without what … would tell`); the camera works without them, and the plugin asks again every 10 seconds |
| Degraded | the device fails to read settings it has answered before (`… keeps the last known ones`); the cameras stay online with those values and the plugin asks again after 10 seconds |
| Unknown | the plugin has started and the device has not answered yet |
| Healthy | otherwise, including a replica that does not hold the device (`follower: …`) |

While the device does not answer, its cameras and sirens read offline, and the plugin tries again every 10 seconds. A
login the device refuses is tried again only every 5 minutes, because Reolink devices lock an account after repeated
wrong passwords; saving the configuration tries at once.

A replica that starts, or takes the device over, while the device does not answer has not learned its channels yet. The
instance is Degraded then, and the cameras keep the state they had until the device answers.

## Limits

- No push events: detections are polled, so they arrive up to 2 seconds late.
- No pan and tilt: the HTTP API moves a camera only while a button is held and has no position to aim at. Use presets.
- No recordings, snapshots, two-way audio, chimes, firmware updates, privacy mode, battery or storage readings.
- Firmware that only knows the older `h264Preview_<NN>_<stream>` RTSP paths shows no picture; use
  the RTSP Camera plugin for its picture.
- A setting the device refuses fails that command. When a command carries several settings, those the device already
  accepted stay, and the next reading, within seconds, shows what it has.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| Degraded with "it did not answer" | HTTP or HTTPS is off on the device, or the address or port is wrong | enable the port under Network, Advanced, Port settings; check `Host`, `Port` and `UseHttps` |
| Degraded with "check the user name and the password" | the device refused the login | correct `Username` and `Password`; if the device locked the account, wait until it unlocks |
| Degraded with "has no free session" | too many clients are logged in to the device | close other clients of the device; the plugin tries again every 10 seconds |
| Degraded with "did not answer with JSON" | the address points at something that is not a Reolink web interface | check `Host` and `Port` |
| Healthy, the camera is online and the tile stays dark | RTSP is off, or the media plane cannot reach the device | enable RTSP on the device; check the address from the media plane's network |
| Degraded with "its HTTPS connection was refused" | the certificate is self-signed and no fingerprint is set, the device has a new certificate, or `Port` is not its HTTPS port | set `CertificateSha256` to the fingerprint the device has now; check `Port` |
| A command fails with "may have been executed" | the answer of the device was lost or came too late | look at the device before sending it again; the plugin reads its settings at once |
| A control is missing | the device does not advertise it to this account | log in with an administrator account; update the firmware |
| A command fails with "refused … with response code" | the device rejected the value | the message carries the device's response code |

## How it works

See the [reference page](../../docs/reference/reolink.md).
