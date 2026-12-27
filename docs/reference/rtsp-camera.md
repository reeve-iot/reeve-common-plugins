# RTSP Camera internals

Configuration, capabilities and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.RtspCamera/README.md).

## Connection model

The plugin holds no connection to the camera and takes no lease. It declares a plane ingest
(`ICameraPlaneIngestSource`): for its own source id it returns `CameraPlaneIngest.Pull` with the stream URL and the
RTSP credentials, and the host registers that with the media plane, which dials the camera when a viewer opens it. The
plugin's host list covers only ONVIF.

Every replica runs the instance and publishes the same camera. Pan and tilt need no lease either: each replica reads
`GetStatus` on its own tick and publishes what the camera said, so the camera is the one source of truth, and any
replica may send a move.

A periodic loop runs every 60 seconds. Each tick sweeps an expired event source, refreshes ONVIF and republishes the
camera. Every tick catches its own errors and logs a warning, so one failure never stops the loop. Stop and dispose
cancel it.

## Declaring the device

The host replaces a device's descriptor and typed state wholesale, whichever replica sent them. A replica that
declared the camera without pan and tilt would therefore erase the controls and position another replica published.

- Without ONVIF, or without the `http.outbound` grant, `StartAsync` declares and publishes the camera at once.
- With ONVIF and the grant, nothing is declared until this replica has asked the camera. The loop asks before its
  first wait, off the start path, so a camera that is down costs its timeouts in the background.
- A camera that did not answer (an `OnvifException`) is still declared, without controls, so a single node is not
  left without the device. On several replicas that hides the controls until the next tick that reaches the camera.
- When a tick learns an absolute range for the first time, the descriptor is declared again with pan, tilt and
  moving. A camera without one is asked again on every tick, never remembered as without.
- Any other exception from the ONVIF path, such as the host's egress refusal for a host outside the grant, aborts the
  tick before the declaration, so the device does not appear until the cause is fixed.

Every published snapshot carries `Online: true`, the attached event source's last state, and the PTZ status when a
range is known. Fields the plugin cannot know stay null; null means unknown, false would mean absent.
`TriggerResyncAsync` declares the descriptor and the state again, and does nothing while the loop is stopped.

## ONVIF

All calls are SOAP 1.2 over plain HTTP with a 5-second timeout, sent to the host and port the operator typed. The SOAP
client in `src/Shared/Onvif/` is the one of the [ONVIF Camera](onvif.md) plugin. An answer over 2 MiB, with a document
type or nested deeper than 64 levels counts as no answer.

| Step | Request | Result |
|---|---|---|
| Clock | `GetSystemDateAndTime` on `/onvif/device_service`, unauthenticated | offset between the camera's UTC clock and ours; zero when unreadable |
| Services | `GetCapabilities` (category `All`) | PTZ and Media service addresses |
| Profile | `GetProfiles` on the Media service | the first profile with a `PTZConfiguration` and a token |
| Node | `GetNode` with the profile's node token, or the first of `GetNodes` without one | the node's supported spaces |
| Range | `AbsolutePanTiltPositionSpace` whose URI is `PositionGenericSpace` | x and y bounds; a missing bound defaults to −1 or 1, and min ≥ max counts as no range |
| Status | `GetStatus` | `Position/PanTilt` x and y, `MoveStatus/PanTilt` `MOVING` or `IDLE` |
| Move | `AbsoluteMove` with both coordinates in the generic space | |

Service addresses the camera advertises are rebased onto the typed host and port, keeping only their path and query:
a camera behind NAT advertises an address Reeve cannot reach.

With an ONVIF username, every request except the clock read carries a WS-Security `UsernameToken` with a
`PasswordDigest`: Base64 of SHA-1 over a fresh 16-byte nonce, the creation time and the password. The creation time is
our clock plus the measured offset, because cameras refuse a timestamp that looks stale by their own clock.

The resolved service, profile and range are cached only when a range was found. A failed `GetStatus` or
`AbsoluteMove` forgets them, so the next call resolves again and a reconfigured camera is asked afresh.

## Commands

`SupportsTypedCommands` is true exactly when an ONVIF host is configured. Commands go through
`SendDeviceCommandAsync` with a `DeviceCommand` carrying `camera.pan` and/or `camera.tilt`.

| Case | Outcome |
|---|---|
| another source id | `ArgumentException` |
| instance stopped | `InvalidOperationException`, nothing sent |
| no ONVIF, no grant, or no known range | `InvalidOperationException` naming the reason |
| a key other than pan or tilt, or a value without a number | `NotSupportedException` / `ArgumentException` |
| one axis only | `GetStatus` first; the other axis holds this replica's last aimed point while the camera reports `MOVING`, else its reported position; neither known throws `OnvifException` |
| camera refuses or does not answer | `OnvifException`, logged as a warning; health is unchanged |
| accepted | returns; the aimed point is remembered and the move is followed |

Targets are degrees divided by 180 (pan) or 90 (tilt), clamped to the camera's range. Following a move polls
`GetStatus` every 500 ms, at most 60 times, publishing each answer. It stops on the first `IDLE` after the first poll,
or, for a camera that reports no movement state, when two polls return the same position. A new move replaces the
running follow.

Health turns Degraded only while no range is known: once the controls exist, a later ONVIF failure publishes an
unknown position and leaves health alone, so replicas do not disagree over one refused request.

## Event sources

Another plugin can report motion and camera events through this camera over the peer channel, using
`CameraEventSourceContract` from `Reeve.PluginAbstractions.Cameras` (protocol version 1). A plugin may publish only
onto devices it owns, so the camera republishes what it is told as its own state and events. No plugin in this
repository attaches this way; Frigate detections reach any camera through the host instead.

| Verb | Effect |
|---|---|
| `attach` | declares what the source reports (motion, motion detection) and its TTL; republishes the descriptor |
| `state` | replaces the source's motion state and publishes |
| `event` | publishes a device event; the type must be a known `camera.*` token |
| `heartbeat` | renews; the reply says whether the source is still attached, so a source learns the owner restarted |
| `detach` | removes the source and republishes the descriptor |

- A frame names the camera's source id and is refused when it is not this instance's. The caller's identity is
  `PeerCallContext.CallerInstanceId`, stamped by the host, never a field of the payload.
- One source at a time: a second is refused while the first is unexpired. A re-attach from the same instance keeps
  the state it already reported.
- Each accepted frame from the source renews its TTL, which is the source's request clamped to 5 seconds – 5 minutes.
- An expired source contributes nothing to any publish. The next 60-second tick removes it and republishes the
  descriptor without its traits, so they linger at most one tick after expiry.
- Peer calls do not cross replicas, so an attachment is held by the replica the source called, and every replica
  sweeps its own.
- Every publish is the union of the camera's own fields and the source's last state, because a partial publish would
  erase the other half.
