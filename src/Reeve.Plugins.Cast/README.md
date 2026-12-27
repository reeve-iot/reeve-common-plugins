# Google Cast

Finds Google Cast devices (Chromecast, Nest speakers and displays, Cast-enabled TVs) over mDNS or from a
static list, keeps one persistent CASTV2 connection to each, and exposes each one in Reeve as a media
player: state, volume, mute, the running app, what is playing, and play/pause/stop/next/previous, seek and
app launch.

## Requirements

- Cast devices reachable from the Reeve backend over TCP, on port 8009 unless a static entry says otherwise.
- For automatic discovery, the backend must receive mDNS (`_googlecast._tcp`) from the devices' network. Where
  multicast does not cross, for example to another VLAN, list the devices in `StaticDevices` instead.
- A Reeve host with Reeve SDK 1.16.0 support.

## Installation

Install **Google Cast** from the plugin marketplace in Reeve, where the official index lists it, then add an
instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/cast`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `MdnsEnabled` | Boolean | yes | `true` | Browse the local network for Cast devices. A value that is not a boolean counts as `true`. |
| `MdnsScanIntervalMinutes` | Integer | yes | `5` | How often to browse again for new or moved devices, 1–1440; values outside are clamped. |
| `StaticDevices` | Text | no | empty | Comma-separated `host` or `host:port` entries for devices mDNS cannot see, where `host` is an IPv4 address or a host name. IPv6 literals are not supported. A missing or unparsable port becomes 8009. |
| `HeartbeatSeconds` | Integer | no | `5` | PING interval, 1–600; values outside are clamped. A connection that receives nothing for three intervals is dropped and reconnected. |
| `AllowUnverifiedDevices` | Boolean | no | `false` | Also connect to receivers that fail Cast device authentication, such as software receivers that are not certified Google Cast hardware. While it is on, anyone on the network can pose as a Cast device. |

## Permissions

None. The plugin speaks raw TLS over TCP and mDNS, which are not subject to the host's outbound HTTP host
list.

## Device authentication

A Cast device presents a short-lived self-signed TLS certificate, so the plugin authenticates the device the way
Chrome does: right after the handshake it sends a challenge, and the device answers with a signature over the
challenge and its TLS certificate, made with a device certificate that chains to Google's Cast root certificates.
The plugin sends Cast commands only to a device that passes. A device that fails, or does not answer within the
10 s connect timeout, is disconnected, logged as `Rejected: the device failed Cast device authentication: <reason>`,
and retried with backoff.

With `AllowUnverifiedDevices` on, the plugin logs a warning when the instance starts, connects without waiting for
the answer, and logs `Accepted unverified …` with the reason when a device fails or does not answer within the
connect timeout. Certificate revocation lists are not checked.

The device certificate also tells devices apart. When another device answers at the address of a known one, the plugin
sends it nothing, with `AllowUnverifiedDevices` too, and logs `Another Cast device answers at this address`. After a
device in `StaticDevices` was replaced, restart the instance.

## Devices and capabilities

One media player per Cast device. A device found over mDNS is identified by its Cast id from the mDNS record
and named by its friendly name. A static entry is identified as `<host>:<port>` and initially named after the
host. List a device in `StaticDevices` only when mDNS cannot see it: a device found both ways appears twice.

| Capability | Control | Notes |
|---|---|---|
| `mediaplayer.state` | read-only | `standby` when no app runs, `idle` when an app runs but plays nothing, otherwise `playing`, `paused` or `buffering`; an unknown player state reads as `on` |
| `mediaplayer.volume` | 0–100 | |
| `mediaplayer.isMuted` | toggle | |
| `mediaplayer.source` | launch an app | the apps the device has reported running since this replica took the device, by display name |
| `mediaplayer.command` | `play`, `pause`, `stop`, `next`, `previous` | need an active media session |
| `mediaplayer.position` | seek, in seconds | needs an active media session |
| `mediaplayer.mediaTitle`, `mediaplayer.mediaArtist`, `mediaplayer.duration` | read-only | the artist falls back to the media subtitle |

The device's idle backdrop (ambient screen) does not count as a running app. `appId`, `transportId`,
`sessionId`, `contentId`, `contentType`, `streamType`, `mediaSessionId` and `idleReason` are kept as unmapped
properties.

A command that cannot be sent fails instead of sending something the device would ignore: a media command or
seek when no media session is active, or launching an app the device has not reported. On a cluster, a
command reaching a replica that is not connected to the device is run by the replica that is; what each outcome
means is in [replicas](../../docs/operations/configuration.md#replicas).

## Health

| State | When |
|---|---|
| Healthy | every device this replica holds is connected (`N Cast devices connected`); a replica that holds no device reports `0 Cast devices connected` |
| Degraded | some devices this replica holds are not connected right now (`connected/total Cast devices connected`) |

Each replica counts only the devices it holds.

## Limits

- Only apps the device has reported running can be launched, by display name or app id. The list is kept in
  memory by the replica connected to the device and starts empty after a backend restart, a failover to another
  replica or an address change, so setting `mediaplayer.source` fails for an app not seen since. It holds at
  most 64 apps; display names over 128 characters are not recorded.
- Connecting to a device, TCP and TLS together, times out after 10 s and is retried with backoff.
- No casting of media: the plugin cannot load a URL or stream onto the device.
- A device that disappears is never dropped: it stays in the count, and the instance Degraded, until the
  instance restarts.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| No devices appear | mDNS does not reach the backend. Check that the backend receives multicast from the devices' network, or list the devices in `StaticDevices`. |
| A device appears twice | It is both in `StaticDevices` and found over mDNS. Remove the static entry. |
| `The Cast device has no active media session, so the PLAY command cannot be sent.` | Nothing is loaded in the running app. Start playback on the device or launch an app first. |
| `The Cast device has not reported an app named '…'` | Launch the app once from a phone so the device reports it; it then appears in the source list until the connection is rebuilt on another replica or after a restart. |
| `Rejected: the device failed Cast device authentication` | The receiver is not certified Google Cast hardware, or something on the network intercepts the connection. Turn on `AllowUnverifiedDevices` only for a receiver you know is not certified. |
| `Another Cast device answers at this address than before` | Another device has the address of a known one. A device found over mDNS is reconnected at its new address by the next scan; for one in `StaticDevices`, correct the address, or restart the instance if the device was replaced. |
| Degraded for good after a device was unplugged or retired | The plugin keeps trying to reach every device it has seen. Restart the instance. |

## How it works

Connection handling, replicas and the wire protocol are described in the
[reference page](../../docs/reference/cast.md).
