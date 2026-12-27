# ONVIF Camera

Adds an ONVIF camera to Reeve from its address and sign-in. The plugin asks the camera for its streams, events and
controls, so nothing else has to be typed. One instance is one camera. The picture becomes a Camera device with motion,
detections, pan, tilt, zoom and presets; tamper detection, digital inputs and relay outputs get devices of their own.
The plugin hands the stream address to Reeve's shared media plane, which pulls the stream and serves it to viewers; the
plugin itself never touches the video.

Use this plugin for a camera that speaks ONVIF, and the [RTSP Camera](../Reeve.Plugins.RtspCamera/README.md) plugin for
a camera with only an RTSP address. Reolink and UniFi Protect cameras have plugins of their own,
[Reolink](../Reeve.Plugins.Reolink/README.md) and [UniFi Protect](../Reeve.Plugins.UniFiProtect/README.md).

## Requirements

- A Reeve host with Reeve SDK 1.16.0 support, with the media plane enabled:
  `cameras.mediaPlane.enabled` in the Helm chart, or the `media-plane` Compose profile together with
  `Cameras__MediaPlane__Enabled`. See the
  [media plane guide](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/operations/media-plane.md).
- ONVIF enabled on the camera. Many cameras ship with it off, or need an ONVIF account of their own in their web page.
- An ONVIF account that may read the media profiles. Presets, relay outputs and the restart can need a higher level
  (operator or administrator).
- The camera's ONVIF port reachable from the Reeve backend over HTTP, and its RTSP port from the media plane.

## Installation

Install **ONVIF Camera** from the plugin marketplace in Reeve, where the official index lists it, then add an instance
under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/onvif`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `Host` | Text | yes | — | The address of the camera: a host name or IP address only, no `http://`, port or path. An IPv4 address is four numbers without leading zeros; an IPv6 literal may be bracketed; a zone id (`%eth0`) is refused, and so are multicast, broadcast and unspecified addresses. |
| `Port` | Text | no | 80 | The ONVIF port, 1–65535. 2020, 8000, 8080 and 8899 are common. |
| `Username` | Text | no | — | The ONVIF account. Set it together with `Password`, or neither. |
| `Password` | Password | no | — | The password of that account, used exactly as typed. |
| `Profile` | Text | no | — | The media profile Reeve shows, by its token or its name. Empty chooses the largest H.264 profile and stays with it. The health of the instance lists the names. |

Invalid configuration makes the instance NotConfigured with a message naming each field at fault, and no device
appears. A message never repeats the password.

### Finding cameras on the network

Once one instance of this plugin exists, every discovery scan of Reeve also searches the local network with
WS-Discovery. The cameras that answer appear under discovered devices with the address and port
filled in; you add the sign-in. Multicast has to reach the backend, so on Kubernetes it needs the host network. A
camera that already has another instance is listed as well; dismiss it.

## Permissions

| Permission | Required | Used for |
|---|---|---|
| `http.outbound` | yes | The camera's ONVIF services and the check of its still picture, only to the host in the instance's own `Host` (any port). |
| `storage` | no | Remembering which camera the instance belongs to, as a hash of its serial number, its devices and the chosen profile. With it, a swapped camera is noticed after a restart, the chosen profile stays the same, and the tamper sensor, inputs and relays of a camera that is off while the plugin starts read offline like the camera itself. |

WS-Discovery sends a UDP multicast to port 3702 and needs no permission. The picture needs none either, since the media
plane dials the stream. Without `http.outbound` the instance is NotConfigured and names the missing grant.

## What travels unencrypted

ONVIF is called over plain HTTP. Whoever can listen on the network between Reeve and the camera sees the user name, the
events, the settings and every command, but not the password: each request carries a one-time digest of it
(WS-Security, and HTTP digest when the camera asks for it). A weak password can be guessed from a recorded digest. A
camera that accepts only HTTP Basic, which would send the password itself, is refused. The RTSP stream is
unencrypted too unless the camera gives an `rtsps://` address; how its sign-in travels is up to the media plane
and the camera.

## Devices and capabilities

| Device | Source id | When |
|---|---|---|
| Camera, named after manufacturer and model | `onvif-<instanceId>` | always |
| Tamper sensor | `onvif-<instanceId>-tamper` | the camera lists or reports a tamper or scene change event |
| Digital input, a sensor for each input | `onvif-<instanceId>-input-<token>` | the camera reports the input |
| Relay output, a switch for each output | `onvif-<instanceId>-relay-<token>` | the camera lists the output |

| Capability | Key | When | Notes |
|---|---|---|---|
| Picture | — | a media profile is found | pulled by the media plane over RTSP |
| Still picture | — | the camera gives it without a sign-in | read by Reeve's snapshot proxy |
| Motion | `camera.motion` | the camera lists or reports a motion event | read-only; on while any motion or intrusion rule of the camera reports it |
| Pan, tilt | `camera.pan`, `camera.tilt` | the camera offers an absolute position | degrees on a nominal scale, as in the [RTSP Camera](../Reeve.Plugins.RtspCamera/README.md#pan-and-tilt) plugin |
| Zoom | `camera.zoom` | the camera offers an absolute zoom position | 0–100 % of its range |
| Moving | `camera.ptzMoving` | the camera offers an absolute position | read-only |
| Preset | `camera.ptzPreset` | at least one preset is saved on the camera | the preset names; write-only |
| Tamper | `sensor.tamperDetected` | on the tamper sensor | |
| Input | `sensor.contactOpen` | on an input | open means the input is active |
| Relay | `switch.channels[0].isOn` | on an output | on means the output is active |

The plugin connects only to the address in `Host`. From the addresses the camera names for its streams and events it
takes the port and the path.

A state the camera has not told is shown as unknown, never as "no motion" or "off". That holds after a start, after the
camera restarts, and while its events do not work. Motion that the camera has not confirmed for 5 minutes becomes
unknown. A relay output has no state until the camera reports one or Reeve switches it; one that returns by itself reads
off again after its delay.

### Events

| Event | When |
|---|---|
| `camera.motionDetected` | every 2 seconds while motion lasts. Reeve turns these into `camera.motionStarted` and `camera.motionStopped`. |
| `camera.objectDetected` | once when a detection starts, with the object class `person`, `vehicle`, `animal`, `face` or `package`, and the name of the camera's rule as the zone when it has one |
| `camera.doorbellPressed` | once when a visitor or ring event starts |
| `raw` with the value `lineCrossed` | on every line crossing, with the name of the camera's rule as the zone |

A detection that is already going on when the plugin starts, or connects again, is not reported, except a ring that was
off until at most a minute before. An event that cannot be delivered within 15 seconds is logged instead.

### Another camera at the same address

An instance belongs to the camera it first met, known by its serial number. When another one answers at the address, the
plugin sends it no command, shows no picture of it, reports the devices offline and becomes Degraded. Correct `Host`, or
run the action **Use the camera at this address now**, and the new camera continues the devices with their history. A
camera that never reported a serial number is taken as it is. One that stops reporting it goes on working, and the
instance is Degraded with a message.

### Restarting the camera

The action **Restart the camera** of the instance asks for a confirmation and then restarts the camera.

## Health

| State | When |
|---|---|
| NotConfigured | the configuration is invalid, or `http.outbound` is not granted |
| Degraded | the camera does not answer (`The camera is not reachable: …`), tried again every 10 seconds |
| Degraded | the camera refuses the sign-in, tried again after a minute and then only every 5 minutes, because cameras lock an account after repeated wrong passwords; saving the configuration tries at once |
| Degraded | another camera answers at the address (`Another camera answers at this address: …`) |
| Degraded | the camera no longer reports its serial number; its devices go on working |
| Degraded | the camera has no media profile, or not the one in `Profile`; the message lists the ones it has |
| Degraded | the camera reports its events and fails to tell its settings; the devices stay online |
| Degraded | the camera's events do not work (`The camera reports no events: …`); the picture and the controls do |
| Degraded | the camera failed to tell a part of its description (`The camera did not tell …`); what it told before is kept |
| Unknown | the plugin has started and the camera has not answered yet |
| Healthy | otherwise, with the chosen profile and the list of all, or `follower: …` on a replica that does not hold the camera |

While the camera does not answer, its devices read offline. Whether the media plane can pull the stream is not part of
the health.

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| Degraded with "did not answer" | wrong `Host` or `Port`, or ONVIF is off on the camera | enable ONVIF on the camera; check the port in its settings |
| Degraded with "refuses the sign-in" | wrong account, no ONVIF account, or the camera takes only HTTP Basic | create an ONVIF account on the camera; enable digest authentication; save the configuration to try at once |
| Healthy, and the tile stays dark | the media plane cannot reach the stream, or the profile is H.265 | check the RTSP port from the media plane's network; choose an H.264 profile in `Profile` |
| No motion, although the camera sees some | motion detection is off on the camera, or it reports a topic the plugin does not know | turn motion detection on; the [reference page](../../docs/reference/onvif.md#events) lists the topics |
| Degraded with "reports no events" | the camera has no free subscription, or the account may not read events | close other ONVIF clients, or restart the camera; use an account with a higher level |
| A command fails with "may have been executed" | the camera's answer was lost or came too late | look at the camera before sending it again |

## How it works

See the [reference page](../../docs/reference/onvif.md).
