# Sonos

Finds Sonos speakers over SSDP or from a static list and exposes each room in Reeve as a media player: playback,
volume, mute, seek, the line-in and TV inputs and the Sonos favourites. It talks to the speakers on the local
network with UPnP SOAP actions on port 1400 and reads their state by polling. No Sonos account or cloud is used.

## Requirements

- Sonos speakers on S1 or S2 firmware with UPnP enabled, which is the default. Reeve reaches each speaker over
  HTTP on port 1400.
- For SSDP discovery, the backend must receive SSDP multicast from the speakers' network. Where it does not
  cross, for example to another VLAN, name one speaker in `StaticSpeakers`.
- A Reeve host with Reeve SDK 1.16.0 support.

## Installation

Install **Sonos** from the plugin marketplace in Reeve, where the official index lists it, then add an instance
under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/sonos`.

The plugin also registers an SSDP matcher for `urn:schemas-upnp-org:device:ZonePlayer:1`, so Reeve's own discovery
suggests it for speakers it finds.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `DiscoveryMode` | Select | yes | `Both` | `Both`: the plugin's own SSDP search plus the static speakers. `StaticOnly`: the static speakers alone. |
| `ScanIntervalMinutes` | Integer | yes | `5` | How often the plugin looks for speakers, 1–1440. A value outside is moved to the nearest limit, with a warning in the log. |
| `PollIntervalSeconds` | Integer | no | `10` | How often each speaker is polled, 1–3600. A value outside is moved to the nearest limit, with a warning in the log. |
| `StaticSpeakers` | Text | no | empty | Comma-separated speaker addresses, e.g. `192.0.2.50`: a host name or IP address, optionally with a port (1400 when left out). |

One speaker of a household is enough, found by SSDP or named in `StaticSpeakers`: the plugin asks it for the
household's zone groups and adds every room it lists.

A static speaker is refused when it is written as a URL, with a path, with a colon but no port, or as an IPv4 address
that could be read in two ways: with leading zeros, in hexadecimal, shortened, or with a number no address has. The
instance is NotConfigured until it is corrected.

## Permissions

| Permission | Why |
|---|---|
| `http.outbound` (required) | to fetch device descriptions and battery status and to send SOAP actions |

The host list is `*`, because speaker addresses come from SSDP answers and from the household's zone groups and are
not known in advance. Without the grant the instance is NotConfigured (`No http.outbound egress granted`) and
reaches no speaker.

## Devices and capabilities

One media player per visible room, identified by the speaker's id (`RINCON_…`) and named by its room. A stereo pair
or a home theatre set is one room. Bonded speakers that Sonos hides, such as a subwoofer, surrounds or the second
speaker of a pair, are not devices.

| Capability | Control | Notes |
|---|---|---|
| `mediaplayer.state` | read-only | `playing`, `paused`, `buffering` (the speaker is changing track or source) or `idle`. A paused or stopped speaker with nothing loaded is `idle`. |
| `mediaplayer.command` | `play`, `pause`, `stop`, `next`, `previous` | Sent to the coordinator of the speaker's group, so it acts on the whole group. |
| `mediaplayer.position` | seek, in seconds | Sent to the group coordinator. Absent for line-in and TV. |
| `mediaplayer.duration` | read-only | Absent for radio streams, line-in and TV. |
| `mediaplayer.volume` | 0–100 | The speaker's own volume, not the group's. |
| `mediaplayer.isMuted` | toggle | The speaker's own mute. |
| `mediaplayer.source` | one of the listed sources | See below. |
| `mediaplayer.mediaTitle`, `mediaplayer.mediaArtist` | read-only | For a radio stream, from the stream's own "artist - title" text. |

A speaker in a group shows the media of its group, read from the coordinator, with its own volume and mute.

### Sources

The list holds the inputs of the group coordinator's model, then the Sonos favourites of the household by title:

| Model | Inputs |
|---|---|
| Connect, Connect:Amp, Port, Play:5 | `Line-in` |
| Arc, Beam, Playbar, Playbase, Arc Ultra | `TV` |
| Amp | `Line-in`, `TV` |

Selecting an input switches the coordinator to it. Selecting a favourite plays it: a radio station or an audio book
directly, anything else by replacing the queue with it and playing from the first track. The favourites are read
again every 5 minutes, on a resync, and before a source command. A value that is neither an input nor exactly one
favourite is refused before anything is sent.

The reported source is `Line-in`, `TV`, `AirPlay` or `Spotify Connect` while one of those plays, and empty
otherwise; a playing favourite is not reported back as the source.

### Vendor properties

Read-only, for raw-property blocks:

| Key | Value |
|---|---|
| `sonos.album` | album of the current track |
| `sonos.queuePosition` | 1-based position of the current track in the queue |
| `sonos.shuffle` | `true` or `false` |
| `sonos.repeat` | `off`, `all` or `one` |
| `sonos.groupCoordinator` | room name of the group's coordinator |
| `sonos.groupMembers` | JSON array of the room names in the group, coordinator first |
| `sonos.batteryLevel`, `sonos.powerSource`, `sonos.charging` | only on battery speakers (Move, Roam); read every 15 minutes |

### Not supported

Grouping and ungrouping speakers, shuffle and repeat control, playing a media URL, announcements, alarms, the media
browser, and the sound settings (bass, treble, balance, loudness, night sound, speech enhancement, crossfade,
subwoofer and surround levels, status light, touch controls). Reeve's media player model has no capability for
them.

Sonos playlists are not offered as sources, unlike in Home Assistant, which lists them with the favourites. A playlist
saved as a Sonos favourite is.

A command fails, instead of reporting success, when it carries no value a speaker accepts or the speaker refuses
it. A command the speaker does not answer in time fails as a timeout, and the speaker may still carry it out. `play`,
`pause`, `stop`, `next`, `previous` and a seek that the speaker refuses because of its current state, such as pausing
a paused speaker or skipping past the last track, are not failures. On a cluster, a command reaching a replica that
does not poll the speaker is run by the replica that does; what each outcome means is in
[replicas](../../docs/operations/configuration.md#replicas).

## Health

| State | When |
|---|---|
| NotConfigured | `DiscoveryMode` or a static speaker is not valid, or `http.outbound` is not granted |
| Healthy | every speaker this replica polls is online (`N speakers online`); a replica that holds no speaker reports `0 speakers online` |
| Degraded | some speakers this replica polls are not online (`online/total speakers online`) |

## Limits

- State comes from polling; the plugin does not subscribe to speaker events, so a change made in the Sonos app shows
  up within `PollIntervalSeconds`. A command through Reeve is followed by an immediate read.
- A poll of a speaker is six requests: its zone groups, volume and mute and three for the group's playback, plus
  its favourites or battery when they are due. A speaker that refuses to return its zone groups, which Sonos does
  in very large households, stays offline.
- The addresses of the other rooms and of a group's coordinator are taken from what a speaker reports, so a
  speaker is trusted to name hosts the plugin then sends requests to.
- A speaker that leaves the household or is bonded into another room goes offline and is never dropped; it stays in
  the count, and the instance Degraded, until the instance restarts.
- Requests time out after 10 s, and after 30 s where the speaker first has to reach a music service to load or start a
  favourite. Speaker XML is parsed with DTDs ignored and refused when it is larger than 4 MiB or nested deeper than 64
  levels; titles, artists and albums are cut to 512 characters, and at most 100 favourites are listed.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| No speakers appear | SSDP does not reach the backend. Put one speaker's IP address in `StaticSpeakers`; the Sonos app shows it under About My System. |
| NotConfigured, naming a static speaker | An entry is not a plain host name or IP address with an optional port. Remove `http://`, any path, and leading zeros. |
| A speaker goes offline and back | A failed poll marks it offline (`poll failed; marking offline` in the log, once until it is back) and the next successful one brings it back. A group member also goes offline while its coordinator cannot be reached. |
| Every request is refused with HTTP 403 | UPnP is turned off for the Sonos system. Turn it on in the Sonos app under Account, Privacy & Security, Connection Security. |
| A favourite cannot be selected | Two favourites share its title, or it was removed. Rename one in the Sonos app. |

## How it works

Polling, replicas and the protocol details are described in the [reference page](../../docs/reference/sonos.md).
