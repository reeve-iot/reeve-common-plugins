# UniFi Protect

Brings the cameras, doorbells, floodlights and sensors of a UniFi Protect console into Reeve. One instance is one
console. The plugin reads the console's official integration API with an API key: it lists the devices, follows
their changes over the console's two WebSocket streams, and writes the settings Reeve can control. Live video goes
through Reeve's shared media plane, which pulls the camera's RTSPS stream from the console; the plugin itself never
touches the video.

The [UniFi](../Reeve.Plugins.UniFi/README.md) plugin is separate: it reads the Network application and only finds
devices on the network.

## Requirements

- A UniFi console that runs Protect and serves the integration API under `/proxy/protect/integration/v1`, and an API
  key for it. Create the key under Settings > Control Plane > Integrations.
- The Reeve backend can reach the console over HTTPS.
- A Reeve host with Reeve SDK 1.16.0 support.
- For live video: the media plane enabled on the Reeve host (see the
  [media plane guide](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/operations/media-plane.md)), able to reach
  the console's RTSPS port (7441), and an RTSPS stream switched on for the camera in Protect.
- For live video and snapshots: a console certificate that the media plane and the Reeve backend trust, for the name in
  `ControllerUrl`. **With the console's default self-signed certificate a camera has no picture**; see
  [pictures and the console's certificate](#pictures-and-the-consoles-certificate).

## Installation

Install **UniFi Protect** from the plugin marketplace in Reeve, where the official index lists it, then add an
instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/unifi-protect`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `ControllerUrl` | Text | yes | | The console's address, e.g. `https://192.0.2.1`. It must be an `https` address without a login, path or query. An IPv4 address is written as four decimal numbers without leading zeros; any other form is refused, and so is an unspecified, multicast or broadcast address. |
| `ApiKey` | Password | yes | | Console API key, sent as `X-API-KEY`. Stored encrypted and never logged. |
| `PinnedCertSha256` | Text | no | | SHA-256 of the console's leaf certificate (DER) in hex, any letter case; `:`, `-` and spaces are ignored. When set, the console is trusted by this pin alone. Needed for a console that uses its default self-signed certificate. |

There is no option to skip TLS verification: a self-signed console is trusted by pinning its certificate thumbprint.
Without a pin the console's certificate has to chain to a root the Reeve host trusts.

### Pictures and the console's certificate

The pin covers what this plugin sends to the console: the API calls and the two streams. The pictures are fetched by
other parts of Reeve, which check the certificate themselves and take no pin:

| Picture | Fetched by | Trusts |
|---|---|---|
| Live video, `rtsps` on port 7441 | the media plane | publicly trusted authorities only |
| Snapshot, `https` | the Reeve backend | the system's authorities and `Tls:TrustedCaCertificates` |

Both also require that the certificate is issued for the host in `ControllerUrl`. A console with its default
self-signed certificate therefore gives devices, events and commands, and no picture. To get pictures, give the
console a certificate from a public authority for a name and use that name in `ControllerUrl`; the console has to
present it on port 7441 too. The plugin logs a warning at start when a pin is set.

## Permissions

| Permission | Why |
|---|---|
| `http.outbound` (required) | to call the console API |

The only host is `config:ControllerUrl:url`: an instance reaches the console its own `ControllerUrl` names and
nothing else. The two WebSocket streams are opened to the same address. See
[permissions and egress](../../docs/operations/configuration.md#permissions-and-egress).

## Devices and capabilities

A device's source id is its kind and its id on the console, for example `camera-66d025b301ebc903e80003ea`. A device
that is removed from the console and adopted again gets a new id there, and so becomes a new device in Reeve.

### Cameras and doorbells

| Capability | Access | From |
|---|---|---|
| `camera.motion` | read | an open `motion` event of the camera |
| `camera.hdrMode` | read, write | `hdrType`, on cameras with `hasHdr`. `auto` and `on` read as on; writing on sets `auto`, writing off sets `off` |
| `camera.microphoneMuted` | read | the inverse of `isMicEnabled`, on cameras with `hasMic` |
| `camera.microphoneVolume` | read, write (1 to 100) | `micVolume`, on cameras with `hasMic` |
| `camera.statusLight` | read, write | `ledSettings.isEnabled`, on cameras with `hasLedStatus` |

| Event | When |
|---|---|
| `camera.objectDetected` | once for each object type a `smartDetectZone`, `smartDetectLine` or `smartDetectLoiterZone` event names, with the console's event id |
| `camera.soundDetected` | once for each sound type a `smartAudioDetect` event names |
| `camera.doorbellPressed` | a `ring` event |
| `camera.motionDetected` | every 2 seconds while a `motion` event is open; the host turns these into the camera's motion stretches |

Object classes are `person`, `vehicle`, `package`, `animal`, `face` and `license_plate`. Sound classes are
`smoke_detector`, `co_alarm`, `siren`, `crying`, `speech`, `bark`, `burglar_alarm`, `car_horn` and `glass_break`.
A camera is declared as a doorbell when its model name contains "Doorbell", because the API has no doorbell flag; a
`ring` event is reported for any camera.

The live picture is the best RTSPS stream that is switched on for the camera in Protect: high, then medium, then low.
The plugin hands the media plane the console's stream address with the host from `ControllerUrl` in place of the IP
address the console names, because that is the name the certificate is issued for.
The plugin never switches a stream on itself. Snapshots come from the console's snapshot endpoint.

### Floodlights

| Capability | Access | From |
|---|---|---|
| `light.isOn` | read, write | reads `isLightOn`; writes `isLightForceEnabled` |
| `light.brightness` | read, write (17 to 100 %) | `lightDeviceSettings.ledLevel`, 1 to 6: 17, 33, 50, 67, 83 and 100 % |

### Sensors

A capability is declared when the sensor's `featureFlags` list it and it is in use: the measurement is switched on in
the sensor's settings, and the mount type fits.

| Capability | Declared when | From |
|---|---|---|
| `sensor.temperature`, `sensor.humidity`, `sensor.illuminance` | the flag is present, the measurement is enabled, and the sensor is not on a leak mount | `stats` |
| `sensor.motionDetected` | as above, for motion | `isMotionDetected` |
| `sensor.contactOpen` | the `open` flag is present and the mount is a door, window or garage | `isOpened` |
| `sensor.leakDetected` | the `waterLeak` flag is present and the sensor is on a leak mount or a leak channel is enabled | `leakDetectedAt` or `externalLeakDetectedAt` holds a time |
| `sensor.tamperDetected` | the `tamper` flag is present | `tamperingDetectedAt` holds a time |
| `sensor.batteryLevel`, `sensor.batteryLow` | the console reports a battery | `wirelessConnectionState.batteryStatus` |

A sensor whose mount or settings change is declared again with its new capabilities.

### Not covered

| Protect feature | Why |
|---|---|
| Door locks | The integration API does not list them. |
| Chimes | The API has no call that plays a chime, and a Reeve chime is a device that plays one. |
| PTZ presets and patrols | The API moves to a slot number but does not list the presets a camera has. |
| Sirens, speakers, relays, fobs, alarm hubs, arm profiles, viewers, the NVR | Not mapped. |
| Floodlight motion (PIR), dark sensing and light mode | A Reeve light has no such members. |
| Smoke and CO alarm state of a sensor, signal strength | Not mapped. |
| Recognised licence plates, detection zones and confidence | The event stream does not carry them. |
| Event clips and event snapshots | The API serves only a live snapshot. |
| Doorbell LCD message, OSD, video mode, smart-detection settings | Not mapped. |

## Health

| State | When |
|---|---|
| NotConfigured | a setting is missing or unusable; the message names it |
| Healthy | connected (`Connected to UniFi Protect <version> at <host>: N camera(s), N light(s), N sensor(s).`), connecting, or another replica holds the connection |
| Unknown | the plugin is stopped |
| Degraded | `http.outbound` is not granted, or the last attempt to reach the console failed; the message gives the reason |

## Limits

- One instance is one console.
- Requests time out after 10 s. A lost connection is retried every 10 to 15 s.
- Rings, detections and motion during an outage are lost; the console has no call to read them later.
- A brightness below 17 % is refused, so an automation that asks for 10 % fails. Home Assistant sets the lowest level
  instead. To darken the light, turn it off.
- A resync while the console is not connected fails, and Reeve shows a general server error. The instance's health has
  the reason; the devices are read again when the connection is back.
- A sensor whose `featureFlags` the console does not report is left out, with a warning in the log.

## Troubleshooting

| Message | Cause and fix |
|---|---|
| `The console at <host> refused the API key (HTTP 401) …` | The key is wrong or was removed. Create one under Settings > Control Plane > Integrations and enter it again. |
| `The console at <host> could not be reached for …` | The address is wrong or the console is down. The end of the message says what failed. |
| `The certificate of the console at <host> does not match the pinned SHA-256.` | Check the *Pinned cert SHA-256* setting. The certificate changes when the console is reset or renews it. |
| `The certificate of the console at <host> is not trusted.` | Set `PinnedCertSha256` for a self-signed console, or give the console a certificate that Reeve trusts. |
| `The connection to the console at <host> was lost (… stream).` | The console or the network dropped it. The plugin connects again. |
| `The console at <host> did not open its devices stream: …` | The REST API answered but the WebSocket did not. Check a proxy in front of the console. |
| `The console at <host> did not open its devices stream in time.` | The console accepted the request and did not answer it within 10 s. Check a proxy in front of the console. |
| Log: `The console at <host> is trusted by its pinned certificate, …`, or a camera without a picture | See [pictures and the console's certificate](#pictures-and-the-consoles-certificate). |
| `The 'http.outbound' permission is not granted, …` | Grant the permission to the plugin. |
| Log: `Camera <id> has no RTSPS stream switched on in UniFi Protect …` | Switch an RTSPS stream on in the camera's settings in Protect. |
| Log: `The console does not say what sensor <name> can measure …` | Update UniFi Protect on the console. |

## How it works

See the [reference page](../../docs/reference/unifi-protect.md).
