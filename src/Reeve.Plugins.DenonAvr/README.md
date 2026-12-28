# Denon and Marantz AV receivers

Controls one Denon or Marantz network AV receiver over its local interface and exposes each of its zones in Reeve
as a media player: power, volume, mute and source per zone, and the sound mode, what is playing and the transport
buttons in the main zone. It reads the receiver's state by polling over HTTP and, with pushed updates on, keeps a
telnet connection so a change made on the receiver or its remote shows at once.

It is a port of Home Assistant's `denonavr` integration. The protocol is implemented in the plugin; no library is
shipped.

## Requirements

- A Denon or Marantz AV receiver with a network port and its HTTP control interface: models that answer
  `/goform/Deviceinfo.xml` on port 80 or 8080, and older ones that serve the `/goform/form…XmlStatus.xml` documents
  on port 80. HEOS speakers without a receiver interface are not supported.
- "Network Control" set to "Always On" on the receiver, or the receiver stops answering in standby.
- The Reeve backend reaches the receiver on port 80 or 8080 and, for pushed updates, on port 23.
- A Reeve host with Reeve SDK 1.17.2 support.

## Installation

Install **Denon and Marantz AV receivers** from the plugin marketplace in Reeve, where the official index lists it,
then add one instance per receiver under Integrations. The release artifact is
`ghcr.io/reeve-iot/reeve-common-plugins/denonavr`.

The plugin registers an SSDP matcher for `urn:schemas-denon-com:device:AiosDevice:1`, so Reeve's own discovery
suggests it, with the address filled in, for receivers of 2016 and later. HEOS speakers announce the same type; an
instance for one stays Degraded because it has no receiver interface. Older receivers announce only the generic
media renderer type and are added by address.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `Host` | Text | yes | none | The IP address or host name of the receiver, without a scheme, port or path. |
| `Zone2` | Boolean | no | `false` | Adds zone 2 as a media player of its own. |
| `Zone3` | Boolean | no | `false` | Adds zone 3 as a media player of its own. |
| `ShowAllSources` | Boolean | no | `false` | Also lists the sources hidden in the receiver's own source menu. |
| `UseTelnet` | Boolean | no | `true` | Keeps a telnet connection for pushed updates. Many receivers accept one such connection only; turn it off when another controller needs it. |
| `PollIntervalSeconds` | Integer | no | `10` | How often the state is read, 2–3600; a value outside is moved to the nearest bound with a warning. |

An address that is not a plain host name or IP address, one that different programs read differently (a shortened,
octal, hexadecimal or plain-number form such as `010.0.0.1` or `127.1`, with or without a trailing dot), an IPv6
address with a zone index, a multicast, broadcast, reserved or unspecified address, and a switch that is neither `true`
nor `false` are refused: the instance reports NotConfigured with the reason and contacts nothing.

## Permissions

| Permission | Why |
|---|---|
| `http.outbound` (required) | to read the receiver's state and send it commands |

The host list is `config:Host:host`: an instance reaches only the address typed into its `Host` field. The telnet
connection is a raw socket to the same address and needs no permission.

## Devices and capabilities

Each zone is one media player. Their source ids are `main`, `zone2` and `zone3`, and zones 2 and 3 are named after
the receiver with `Zone2` or `Zone3` appended.

| Capability | Control | Notes |
|---|---|---|
| `mediaplayer.isOn` | toggle | power of the zone; off is the receiver's standby for that zone |
| `mediaplayer.state` | read-only | `off` or `on`; in the main zone of a receiver on port 80 also `playing`, `paused` and `idle` while a network audio source is selected |
| `mediaplayer.volume` | 0–98 | the receiver's absolute scale: 0 is −80 dB and 98 is +18 dB; a reading between two whole numbers is rounded to the nearest one, and a command to the nearest half step |
| `mediaplayer.isMuted` | toggle | |
| `mediaplayer.source` | one of the listed sources | the names shown on the receiver, renamed sources included, except that sources renamed to the same name keep their original names; hidden sources are left out unless `ShowAllSources` is on |
| `mediaplayer.soundMode` | one of the listed modes | main zone only; the receiver's reported mode is grouped into `MOVIE`, `MUSIC`, `GAME`, `STEREO`, `DOLBY DIGITAL`, `DTS SURROUND` and the other selectable modes, and the exact reported text is the unmapped property `soundModeReported` |
| `mediaplayer.command` | `play`, `pause`, `stop`; on port 80 also `next`, `previous` | main zone only, declared when the receiver has a network audio source, and accepted while one is selected |
| `mediaplayer.mediaTitle`, `mediaplayer.mediaArtist` | read-only | main zone of a receiver on port 80, while a network audio source plays |

After a power, source, volume or mute command the plugin reads the zone back for up to 3 seconds, or 10 seconds when the
command switches the zone on. The command fails when the receiver reports another value, which the message names, such
as its own volume limit, or when nothing changed, which reads as sent but not confirmed. A command to a zone in standby
is not sent, unless it switches the zone on.

A receiver ignores a sound mode it does not support and says nothing, so after sending one the plugin reads the sound
mode back for up to 3 seconds, or 10 seconds when the same command switches the zone on. The command fails, naming the
mode, when the receiver neither reports it nor changes its report within that time. When the command also changes the
power or the source, or Reeve did so a moment before, or the command starts, stops or skips playback, or leaves `ALL ZONE STEREO`, the report changes for that reason
too. Then the receiver has to report the new power and source and, for one second, the mode or its family; otherwise
the command fails as sent but not confirmed. That cannot be told for `AUTO`, `STANDARD`, `MOVIE`, `MUSIC`, `GAME` and `ALL ZONE STEREO`, which may
rightly leave the report as it was or name another mode, so these are accepted once sent. `DOLBY DIGITAL`,
`DTS SURROUND`, `VIRTUAL`, `DIRECT` and `PURE DIRECT` are also accepted when the unchanged report still names that
family.

A command fails, instead of reporting success, when it names a source or sound mode the zone does not have, when a
transport command arrives while no network audio source is selected, when the receiver is offline or refuses the
request, or when something else answers at its address. When the receiver does not answer in time or the connection
breaks, the error says that the command may have been executed. A command with several values is checked completely
before the first value is sent. On a cluster, a command reaching a replica that does not hold the receiver is run by
the replica that does; what each outcome means is in [replicas](../../docs/operations/configuration.md#replicas).

## Health

| State | When |
|---|---|
| NotConfigured | the address or a switch is invalid, or `http.outbound` is not granted |
| Healthy | the receiver answered the last reading, or another replica holds the receiver |
| Degraded | the receiver did not answer the last reading, or answered with something else than its state (its zones are offline), another receiver answers at the address, or a configured zone does not exist on the receiver |

## Limits

- A receiver of 2016 or later (port 8080) reports nothing about what is playing on its local interface, so its
  state is `on` or `off` only and it has no `next` and `previous`.
- A receiver does not say whether network audio is playing or paused. The plugin shows `paused` after its own pause
  command until playback is resumed, the source changes or the track ends.
- Not modelled: the tuner's band, frequency and state, album and cover art, favourite stations, Audyssey and
  Dynamic EQ settings, tone control, relative volume steps, and the other receiver settings Home Assistant's
  library can change.
- The sound mode belongs to the main zone only.
- A receiver is told apart by the MAC address in its device information. Older models without that document (read
  through the status documents only) cannot be told apart: any receiver that takes the address is controlled as the
  same one. A replaced receiver is also accepted after a restart of the instance.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| Degraded, "could not be read" or "did not answer in time" | The receiver is unreachable or in deep standby. Check the address, and set "Network Control" to "Always On" on the receiver. |
| Degraded, "answers as …, not as …" | Another receiver has the address. Give the old one its address back, for example with a DHCP reservation, or restart the instance to control the new one. |
| Degraded, "reports no zone 2" | The receiver has no such zone. Turn `Zone2` or `Zone3` off. |
| Changes made with the remote show only after the poll interval | The telnet connection is not up: another controller holds it, or port 23 is blocked. The diagnostics show `telnetConnected`. |
| Another app loses its connection to the receiver | The receiver accepts one telnet connection. Turn `UseTelnet` off. |
| A source is missing | It is hidden in the receiver's source menu. Unhide it there or turn `ShowAllSources` on. |
| Play, pause or stop is refused | The main zone is not on a network audio source. |

## How it works

The interfaces, polling, pushed updates and replicas are described in the
[reference page](../../docs/reference/denonavr.md).
