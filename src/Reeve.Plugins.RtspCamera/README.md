# RTSP Camera

Adds a camera to Reeve by its RTSP address and shows it as a Camera device. One instance is one camera. The plugin
hands the address to Reeve's shared media plane, which pulls the stream and serves it to viewers; the plugin itself
never touches the video. Give it the camera's ONVIF address as well and the camera gets pan and tilt controls.

For a camera that speaks ONVIF, the [ONVIF Camera](../Reeve.Plugins.Onvif/README.md) plugin finds the stream itself and
adds motion, detections, zoom, presets and relay outputs.

An RTSP stream carries no motion or detections, so on its own the camera offers the picture and, with ONVIF, pan and
tilt. Detections from Frigate are added to the camera by the [Frigate detections](../Reeve.Plugins.FrigateEvents/README.md)
plugin.

## Requirements

- A Reeve host with Reeve SDK 1.17.2 support, with the media plane enabled:
  `cameras.mediaPlane.enabled` in the Helm chart, or the `media-plane` Compose profile together with
  `Cameras__MediaPlane__Enabled`. See the
  [media plane guide](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/operations/media-plane.md).
- A camera with an `rtsp://` or `rtsps://` stream that the media plane can reach.
- For pan and tilt: an ONVIF service on the camera that the Reeve backend can reach over HTTP, and that offers an
  absolute pan/tilt position (see [Pan and tilt](#pan-and-tilt)).

## Installation

Install **RTSP Camera** from the plugin marketplace in Reeve, where the official index lists it, then add an instance
under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/rtsp-camera`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `CameraName` | Text | yes | — | The name the device gets when it first appears, e.g. `Terrace`. Rename it later on the device. |
| `StreamUrl` | Text, secret | yes | — | The stream address, `rtsp://host[:port]/path` or `rtsps://…`, e.g. `rtsp://192.0.2.10:554/stream1`. It must not carry a login or password. |
| `Username` | Text | no | — | The RTSP login, if the camera requires one. |
| `Password` | Password | no | — | The RTSP password. Kept apart from the URL and joined to it only by the media plane when it dials. |
| `OnvifHost` | Text | no | — | The ONVIF address: a host name or IP address only, no `http://`, port or path. An IPv6 literal may be bracketed; a zone id (`%eth0`) is refused. Leave empty for a camera without pan and tilt. |
| `OnvifPort` | Text | no | 8000 | The ONVIF port, 1–65535. Cameras differ; 80, 2020 and 8899 are common. |
| `OnvifUsername` | Text | no | — | The ONVIF account, often not the RTSP login. Set it together with `OnvifPassword`, or neither. |
| `OnvifPassword` | Password | no | — | The ONVIF account's password. It is never sent; each request carries a one-time digest of it. |

The ONVIF fields take the same values as the `onvif` section of a Frigate camera. Every field except the two
passwords is trimmed; a password is used exactly as typed.

Invalid configuration makes the instance NotConfigured with a message naming each field at fault, and no device
appears. That covers an empty name or stream URL, a URL that is not `rtsp`/`rtsps`, has no host or carries
credentials (the message never repeats them), ONVIF fields filled in without `OnvifHost`, a malformed ONVIF host or
port, and only one of the ONVIF username and password.

## Permissions

| Permission | Required | Used for |
|---|---|---|
| `http.outbound` | no | ONVIF requests for pan and tilt, only to the host in the instance's own `OnvifHost` (any port). |

The picture needs no permission, since the media plane dials the stream. Without `http.outbound` the camera works
without pan and tilt and the instance reports Degraded, naming the missing grant.

## Devices and capabilities

The instance creates one Camera device with source id `camera-<instanceId>`, so changing the address or the name
updates the same device.

| Capability | Key | When | Notes |
|---|---|---|---|
| Picture | — | always | served by the media plane |
| Pan | `camera.pan` | the camera offers an absolute position | degrees, positive right; controllable |
| Tilt | `camera.tilt` | the camera offers an absolute position | degrees, positive up; controllable |
| Moving | `camera.ptzMoving` | the camera offers an absolute position | read-only |

The device reads Online while the instance runs with a valid configuration. That is not a statement about the camera:
nothing watches an RTSP camera until a viewer opens it, so an unplugged camera still reads Online until someone looks.

### Pan and tilt

The controls appear only for a camera whose PTZ node offers ONVIF's generic absolute position space
(`PositionGenericSpace`): Reeve's pan and tilt are positions, and a camera that only moves relatively has none to aim
at. The plugin aims with `AbsoluteMove` and reads the position and movement from `GetStatus`.

| Axis | Reeve | ONVIF generic space |
|---|---|---|
| Pan | degrees, positive right | x × 180 |
| Tilt | degrees, positive up | y × 90 |

The generic space has no unit, so these degrees are a nominal scale: the slider range is the camera's own range in
that scale, its ends are the ends of the camera's travel, and a target outside the range is clamped to it. A command
that sets only one axis holds the other where the camera points, or where it is heading while still moving. A command
returns once the camera accepted the move and fails otherwise.

The position refreshes once a minute, and every half second for up to 30 seconds after a move until the camera
reports itself idle. A position the camera does not report is shown as unknown, never as 0. A camera that gains an
absolute position later gets its controls within a minute, without a restart.

## Health

| State | When |
|---|---|
| NotConfigured | the configuration is invalid; the message lists every problem |
| Degraded | ONVIF is configured but `http.outbound` is not granted (`Pan and tilt are off: …`) |
| Degraded | the camera has not answered ONVIF yet, does not answer, refuses a request, has no PTZ service or PTZ profile, or offers no absolute position (`Pan and tilt are not available: …`) |
| Healthy | otherwise, including a camera without ONVIF |

Health is about the plugin, not the picture. Whether the media plane can pull the stream is not part of it, and a
move the camera refuses fails that command without changing health.

## Limits

- One camera per instance, one stream per camera.
- Pan and tilt only: no zoom, presets, relative or continuous moves, and no control for a camera without an absolute
  position.
- ONVIF is called over plain HTTP.
- No motion, detections or night-vision state from the plugin itself.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| The camera shows a dark tile while the plugin is Healthy and the device Online | the media plane is not deployed or cannot reach the stream | enable the media plane; check the RTSP address and login from the plane's network |
| The configuration is refused with "The URL carries a login or a password" | `user:pass@` in `StreamUrl` | move them to `Username` and `Password` |
| No pan and tilt controls, Degraded naming `http.outbound` | the grant is missing | grant `http.outbound` to the plugin |
| No controls, Degraded with "offers no absolute pan and tilt position" | the camera moves only relatively | nothing to configure; such a camera gets no controls |
| No controls, Degraded with "did not answer" | wrong `OnvifHost` or `OnvifPort`, or the camera is unreachable | check the port in the camera's ONVIF settings; the plugin retries every minute |
| The camera device does not appear, and the log shows an egress refusal for the ONVIF host | the ONVIF host is not among the instance's allowed hosts | allow the host in the plugin's grant, or clear `OnvifHost` |
| A command fails with "the camera did not say where it points" | a one-axis command on a camera that reports no position | send both axes |

## How it works

See the [reference page](../../docs/reference/rtsp-camera.md).
