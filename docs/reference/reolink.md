# Reolink internals

Configuration, capabilities and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.Reolink/README.md).

## Connection model

The plugin talks to the device only over its HTTP API, `POST /cgi-bin/api.cgi`, with a JSON list of commands in each
request. It does not speak Reolink's Baichuan protocol on port 9000, ONVIF or the webhook interface, so it has no
push channel and polls.

One replica talks to the device. Before its first request a replica takes the connection lease
`reolink:<instanceId>`; a replica that is refused reports Healthy as a follower and asks again every 15 to 22 seconds. The
holder probes the lease before every tick and, when it is lost, stops polling without marking any device offline.
The new holder declares and publishes everything again.

A command that reaches a follower is handed to the holder with `SendDeviceCommandToHolderAsync` and is not retried.
A resync on a follower goes to the holder as well.

The picture needs no lease: `GetPlaneIngestAsync` answers on every replica from the configuration alone, with
`CameraPlaneIngest.Pull` for `rtsp://<Host>:<RtspPort>/Preview_<NN>_<Stream>` and the account of the instance, where
`NN` is the channel number plus one in two digits.

## Session

After every login the plugin asks `GetLocalLink` for the MAC address before it sends anything else with the new session.
The first answer after the instance starts or takes the lease is the identity of the device and part of every source id;
a later login that finds another MAC address is logged out and nothing else is sent. A device swapped behind a live
session should not know its token, so that the next request leads to a login and the same check; should it accept the
token, the full reading once a minute, which asks for the MAC address too, notices it. The MAC address is the identity
because Home Assistant ties its configuration of a device to it, and a device that does not report it is refused. Home Assistant
builds its device and entity ids from the UID of `GetP2p` when the device reports one; the plugin does not, because not
every device does, and an id must not change when it starts to. A serial number is reported too, but nothing shows that
it is unique. The picture is an exception on a replica that does not hold the device: it knows only the configured address, so
it can hand out the stream of the new device for a camera of the old one.

`Login` returns a token and its lease time, and every later request carries the token in its query string. The
client logs in again five minutes before the lease ends, after logging the old session out; what the device answers to
the logout is not read, because some firmware answers with text that is not JSON. A reply with response
code −6 means the device no longer knows the session, which happens when it restarts: the plugin logs in and sends the
request once more, because the device ran none of it. Stopping the instance and losing the lease log out, because a
device allows only a few sessions. A login that is under way when the instance stops is allowed to finish, so that its
session can be closed. A stop takes at most 4 seconds, or less when the host gives up earlier; what the device has not
answered by then is abandoned. A login refused for the account is not repeated for five minutes.

Requests are serialised, time out after 10 seconds, and carry at most 30 commands; a longer list is sent as several
requests. A reply list with another length than the request list is refused.

## Describing the device

Once a minute, and on a resync, the holder reads the whole device:

| Command | Used for |
|---|---|
| `GetDevInfo` | the device name, for a channel without a name of its own |
| `GetChannelstatus` | the channels, their names and whether a camera is connected |
| `GetAbility` | which features each channel advertises |
| `GetNetPort` | whether RTSP is on, and its port, for the health report |
| `GetLocalLink` | the MAC address, compared with the one this instance knows |

and, for each connected channel, `GetIsp`, `GetIrLights`, `GetWhiteLed`, `GetPowerLed`, `GetZoomFocus` with its
range, `GetPtzPreset`, `GetEvents`, `GetMdState` and `GetAiState`. A command the channel does not know answers with
response code −9 or −26, which reads as "not there". Any other error is not an absence: a setting the device has
answered before keeps its capability and its last value, the health names it, and the device is read again after 10
seconds. This lasts through an outage and while a channel is offline. The same holds when one of the commands about the
whole device fails. When a setting the plugin has never had fails with −8, −12, −13 or −17, the camera is declared once a
later reading is complete, or after the third without what is missing; each channel counts its own readings, and a
camera that reconnects or is connected later is treated the same. Until the setting is read, the health names it and the
device is read again every 10 seconds. A channel the device no longer lists reads offline.

A channel whose ability `battery` is above 0 is not asked for `GetWhiteLed`, `GetZoomFocus` and `GetPtzPreset`, which
can wake its camera.

A device that does not answer `GetChannelstatus` from the start is refused with a message asking for a firmware update.

| Capability | Declared when |
|---|---|
| Motion | `GetEvents` or `GetMdState` answers |
| Night vision | `GetIsp` carries `dayNight` and the ability `ispDayNight` is not 0 |
| Infrared lights | the ability `ledControl` is above 0 and `GetIrLights` carries a state |
| Floodlight, brightness | the ability `floodLight` or `supportFLswitch` is above 0 and `GetWhiteLed` answers; brightness when it carries `bright` |
| Status light | the ability `powerLed` or `indicatorLight` is above 0 and `GetPowerLed` carries a state |
| Zoom | `GetZoomFocus` carries a zoom range whose maximum is above its minimum |
| Preset | `GetPtzPreset` lists at least one enabled preset with a name |
| Siren device | the ability `supportAudioAlarm` or `alarmAudio` is above 0 |

The descriptor is declared again whenever the channel's name or this set changes.

## Values

| Reeve | Device |
|---|---|
| night vision `auto`, `off`, `on` | `dayNight` `Auto`, `Color`, `Black&White` |
| infrared lights `auto`, `off` | `IrLights.state` `Auto`, `Off` |
| floodlight on, off | `WhiteLed.state` 1, 0 |
| floodlight brightness | `WhiteLed.bright`, the same number |
| status light on, off | `PowerLed.state` `On`, `Off` |
| zoom in percent | `zoom.pos`, scaled over the reported range and rounded |
| object class `person`, `vehicle`, `animal`, `face`, `package` | `people`, `vehicle`, `dog_cat`, `face`, `package` |

A reading outside these tables is published as unknown. A zoom of 0 % is the minimum of the range and 100 % its
maximum; a target outside 0–100 is clamped.

## Detections

Every 2 seconds the holder asks each connected channel for `GetEvents`, or for `GetMdState` and `GetAiState` when the
channel does not know `GetEvents`. Two seconds is the interval at which Reeve expects `camera.motionDetected` to
repeat. An object detection and a doorbell press are reported on the reading in which their flag first reads 1; the
first reading after a start, a takeover or an outage only sets the baseline. A reading the device failed is skipped: the
next one is compared with the last that succeeded. A detection
class the device marks as unsupported is ignored. Older firmware answers `GetAiState` with a plain 0 or 1 for each
class. When `md` is marked unsupported, motion is read from the `other` class, the infrared sensor of a battery camera.
Every event carries the time of the reading, which only the holder takes.

## Commands

The plugin takes typed canonical commands only. It translates every value of a command before it sends anything, so
a command with an unknown key, a capability the camera lacks, a value outside the table or an unknown preset is
refused whole.

| Key | Request |
|---|---|
| `camera.nightVision` | `GetIsp`, then `SetIsp` with the `Isp` it answered and the new `dayNight` |
| `camera.nightVisionIllumination` | `SetIrLights` |
| `camera.light`, `camera.lightBrightness` | one `SetWhiteLed` carrying the values the command set |
| `camera.statusLight` | `SetPowerLed` |
| `camera.zoom` | `StartZoomFocus` with `op` `ZoomPos` |
| `camera.ptzPreset` | `PtzCtrl` with `op` `ToPos` and the id of the preset with that name |
| `siren.isOn` | `AudioAlarmPlay` with `alarm_mode` `manul` and `manual_switch` 1 or 0 |

The requests of one command travel in one HTTP request. A reply that is an error, or whose response code is not 200,
fails the command with the command name and the code, and the device is read again at once. A command that was sent
and whose answer is late, lost or unreadable fails as possibly executed, and the device is read again; the state of
the siren, which the device does not report, is then unknown and not published. A command that never reached the
device says so. After a command the device accepted, the plugin publishes the state it asked for; the next reading of
the device replaces it. A command waits for a running poll to finish, so the two never interleave.

## Failures

A request that fails, times out or is refused marks every camera and siren of the instance offline, reports
Degraded with the reason, and is tried again after 10 seconds, starting with a full description of the device.
