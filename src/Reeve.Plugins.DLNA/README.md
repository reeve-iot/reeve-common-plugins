# DLNA / UPnP AV (Media Renderers)

Finds UPnP AV media renderers (smart TVs, AV receivers, soundbars, network speakers) over SSDP or from a
static list, and exposes each one in Reeve as a media player. It controls them with UPnP SOAP actions on the
AVTransport and RenderingControl services and reads their state by polling.

## Requirements

- Renderers that implement `MediaRenderer:1` with the `AVTransport:1` service. `RenderingControl:1` is
  optional and enables volume and mute.
- The Reeve backend reaches the renderers' HTTP control URLs.
- For SSDP discovery, the backend must receive SSDP multicast from the renderers' network. Where it does not
  cross, for example to another VLAN, list the renderers in `StaticRenderers`.
- A Reeve host with Reeve SDK 1.16.0 support.

## Installation

Install **DLNA / UPnP AV (Media Renderers)** from the plugin marketplace in Reeve, where the official index
lists it, then add an instance under Integrations. The release artifact is
`ghcr.io/reeve-iot/reeve-common-plugins/dlna`.

The plugin also registers an SSDP matcher for `urn:schemas-upnp-org:device:MediaRenderer:1`, so Reeve's own
discovery suggests it for renderers it finds.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `DiscoveryMode` | Select | yes | `Both` | `Both`: the plugin's own SSDP scan plus the static renderers. `StaticOnly`: the static renderers alone. |
| `ScanIntervalMinutes` | Integer | yes | `5` | How often the plugin sends its own SSDP search (in `Both`) and tries the static renderers that are not connected, 1–1440; values outside are clamped. |
| `PollIntervalSeconds` | Integer | no | `10` | How often each renderer is polled for transport state, track, position, volume and mute, 1–3600; values outside are clamped. |
| `StaticRenderers` | Text | no | empty | Comma-separated device-description URLs, e.g. `http://192.0.2.50:8200/rootDesc.xml`, for renderers SSDP does not reach. |

## Permissions

| Permission | Why |
|---|---|
| `http.outbound` (required) | to fetch device descriptions and send SOAP actions |

The host list is `*`, because renderer addresses come from SSDP answers and are not known in advance. Without
the grant the instance is NotConfigured (`No http.outbound egress granted`) and reaches no renderer.

## Devices and capabilities

One media player per renderer, identified by its UDN and named by its `friendlyName`.

| Capability | Control | Notes |
|---|---|---|
| `mediaplayer.state` | read-only | `PLAYING` → `playing`, `PAUSED_PLAYBACK` / `PAUSED_RECORDING` → `paused`, `STOPPED` / `NO_MEDIA_PRESENT` → `idle`, `TRANSITIONING` → `buffering`, anything else → `on` |
| `mediaplayer.command` | `play`, `pause`, `stop`, `next`, `previous` | AVTransport `Play`, `Pause`, `Stop`, `Next`, `Previous` |
| `mediaplayer.position` | seek, in seconds | AVTransport `Seek` to a relative time |
| `mediaplayer.source` | a media URL | AVTransport `SetAVTransportURI` with no metadata; the list of options is empty |
| `mediaplayer.volume` | 0–100 | only with RenderingControl; scaled against the maximum the renderer's service description declares, 100 when it declares none or does not answer three times in a row; absent until then |
| `mediaplayer.isMuted` | toggle | only with RenderingControl |
| `mediaplayer.mediaTitle`, `mediaplayer.mediaArtist`, `mediaplayer.duration` | read-only | from the track metadata; the artist falls back to `creator` |

Volume and mute are read and set on the `Master` channel. A command fails, instead of reporting success, when
the renderer lacks the service it needs, when it carries no value a renderer accepts, or when the SOAP call
fails. On a cluster, a command reaching a replica that does not poll the renderer is run by the replica that
does; what each outcome means is in [replicas](../../docs/operations/configuration.md#replicas).

## Health

| State | When |
|---|---|
| NotConfigured | `DiscoveryMode` is set to a value the plugin does not recognise, or `http.outbound` is not granted |
| Healthy | every renderer this replica polls is online (`N renderers online`); a replica that holds no renderer reports `0 renderers online` |
| Degraded | some renderers this replica polls are not online (`online/total renderers online`) |

Each replica counts only the renderers whose lease it holds.

## Limits

- Only version-1 device and service types in the standard UPnP namespace are recognised. A renderer that
  uses a non-standard namespace or offers only version-2 services is not discovered.
- State comes from polling; the plugin does not subscribe to renderer events, so changes show up within
  `PollIntervalSeconds`.
- A static renderer that cannot be fetched, such as a TV that is off, is tried again every `ScanIntervalMinutes`.
- Requests to renderers time out after 10 s, so an unresponsive renderer is marked offline about 10 s after it
  stops answering, and a hung description fetch holds up the rest of that SSDP scan for at most that long. One
  scan resolves at most 64 renderers, and at most 4 announced by any one address.
- An SSDP answer is used only when its `LOCATION` is an http(s) URL on the address that sent the answer.
- A renderer's control and service-description URLs must be on the same host as its description: the same name,
  or names that resolve to a common address (so a static renderer configured as `http://tv.lan:49152/desc.xml`
  may name its control URLs by IP, or the reverse; each lookup waits at most 5 s). Any other URL is ignored, and a
  renderer whose AVTransport control URL points elsewhere is not discovered.
- The HTTP client follows redirects, and the plugin cannot turn that off; a description, service description or
  SOAP reply that was redirected to another host is discarded.
- Renderer XML is parsed with DTDs ignored, and a document over 1 MiB or nested deeper than 64 levels is refused;
  track title and artist are cut to 512 characters.
- A renderer is marked offline by a failed poll, the first one included. Stopping the instance does not mark its
  renderers offline.
- A renderer is checked by the UDN in its description when it comes back from offline, every `ScanIntervalMinutes`,
  and before a command when the last check is older than 30 seconds. A device with a different UDN at its address gets
  no command of the old one and becomes a device of its own once a scan finds it. A description that cannot be read is
  not taken for another device.
- A renderer that has not answered for 24 hours is dropped at the next scan and no longer counts towards the
  instance's health. Another replica waiting for it polls it for its own 24 hours, so with two replicas this can take
  up to 48 hours. Once the renderer answers again, the next scan connects it, within `ScanIntervalMinutes`.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| No renderers appear | SSDP does not reach the backend, or the renderer is not `MediaRenderer:1` with `AVTransport:1`. Add its description URL to `StaticRenderers`. |
| A static renderer never appears | Its description could not be fetched (the backend log has a `failed to resolve` warning from the first attempt), or it is not valid XML or lacks a UDN, a `friendlyName` or an `AVTransport:1` service, which is skipped without a log line. Fix the URL or the renderer; the next attempt follows within `ScanIntervalMinutes`. |
| `play` fails with a SOAP fault | Many renderers answer `Play` with a SOAP fault when no media is loaded. Set `mediaplayer.source` to a media URL first. |
| A renderer stays offline although its address answers | Another device has taken over the address (`another device answers` in the log). Set `StaticRenderers` to the address the renderer has now. |
| A renderer stays offline and a new one appears after a factory reset or firmware update | The renderer has a new UDN and is a new device in Reeve. Move automations and dashboards to the new device and remove the old one. |
| A renderer goes offline and back | A failed poll marks it offline (`poll failed; marking offline` in the log) and the next successful one brings it back; check the renderer's network connection. |
| Degraded after a renderer was unplugged or retired | The plugin polls a silent renderer for 24 hours on each replica before it drops it. Restart the instance to drop it at once. |

## How it works

Polling, replicas and the SOAP details are described in the [reference page](../../docs/reference/dlna.md).
