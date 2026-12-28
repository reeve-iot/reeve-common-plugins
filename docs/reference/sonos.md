# Sonos internals

Configuration, capabilities and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.Sonos/README.md).

## Connection model

Each speaker of an instance is polled by one replica only: the one holding that instance's connection-ownership lease
for the speaker, whose resource id is the speaker's id (`RINCON_…`). A replica refused the lease retries every 10–15 s
until it wins it. The holder probes the lease every 30 s; a lost lease, or a probe that throws, stops the poll loop,
releases the lease and puts the speaker back on the retry schedule. A poll that is under way then publishes nothing.
The holder also probes the lease before it reports a speaker online or offline, and leaves the report to the new
holder when the lease is lost. A probe without an answer after 3 s releases nothing: the report waits for the next
poll, the release for the next probe. On a single-replica host the plugin always polls.

Discovery runs on every replica, every `ScanIntervalMinutes`: the SSDP search for
`urn:schemas-upnp-org:device:ZonePlayer:1` (in `Both`) with a 3 s listening window, then the static speakers. Each
address found is asked for its description and its zone group state, and every visible member of that state is
described at its reported address and connected. All of this runs in parallel, so a speaker that does not answer delays
only the members of its own group: a member waits for its coordinator's description, because the coordinator's model
decides the inputs on offer. A speaker found again at another address has its poll loop and lease replaced. A description
or zone group state that cannot be read skips only that speaker or household.

Any speaker of a household returns the same zone group state, and that state can be out of date, so it does not prove
which speaker is at an address. Before every poll and before every step of a command the plugin therefore reads the
description at the address it is about to use, the speaker's or its coordinator's, and compares the id. On a mismatch it
sends nothing, asks the device that answered where the speaker is, and starts a discovery there; it repeats that after 5,
10, 20, 40 and 80 s until the speaker is found at another address. What remains is the moment between reading the
description and the next request: one request for a command step, the rest of the poll for a reading.

A group member reads the playback of its group from the coordinator's address, whichever replica polls the
coordinator, and sends transport commands there. Requests are stateless HTTP, so the lease decides only who
publishes a speaker's state.

Resync polls each speaker this replica holds once, one after another, and reads the favourites again. The plugin
does not retry a command the host forwarded to the lease holder.

## Protocol

Everything is SOAP 1.1 over HTTP on the speaker's control port, at the fixed control paths of a Sonos player:

| Service | Control path | Actions used |
|---|---|---|
| ZoneGroupTopology | `/ZoneGroupTopology/Control` | `GetZoneGroupState` |
| RenderingControl | `/MediaRenderer/RenderingControl/Control` | `GetVolume`, `GetMute`, `SetVolume`, `SetMute` on channel `Master` |
| AVTransport | `/MediaRenderer/AVTransport/Control` | `GetTransportInfo`, `GetPositionInfo`, `GetTransportSettings`, `Play`, `Pause`, `Stop`, `Next`, `Previous`, `Seek`, `SetAVTransportURI`, `RemoveAllTracksFromQueue`, `AddURIToQueue` |
| ContentDirectory | `/MediaServer/ContentDirectory/Control` | `Browse` of `FV:2`, the Sonos favourites |

The description is `/xml/device_description.xml`; its root device must be a `ZonePlayer:1`, and gives the speaker
id (the UDN without `uuid:`), `roomName` and `modelName`. The battery of a portable speaker is
`/status/batterystatus`; a speaker that answers it with anything but battery data has no battery and is not asked
again.

The zone group state lists the groups, each with its coordinator and its members, their room names, their
description URLs and whether they are invisible. A member's address is used only when its `Location` is an `http`
URL ending in the description path, with a plain IPv4 host on port 1400 that is not loopback, link-local, multicast,
broadcast, unspecified or reserved. A speaker id is `RINCON_` followed by letters and digits, 64 characters at most.

The host's HTTP client follows redirects, and a plugin cannot turn that off. A response that finally came from another
host is discarded, but that host has already received the request by then. The backend checks every hop against its
address rules and the granted hosts, which are `*` here.

A HTTP 500 that carries a UPnP error code is a refusal by the speaker, and fails the command. The one exception is
code 701, 711 or 712, which a speaker returns when the transport cannot make the transition, on `Play`, `Pause` or
`Stop` of a transport command: the plugin then reads `GetTransportInfo`, and the command succeeds when the speaker is
already there (`PLAYING` or `TRANSITIONING`; `PAUSED_PLAYBACK` or `STOPPED`; and `STOPPED` respectively). A seek,
`Next` or `Previous` refused with these codes fails and names what was refused. A refusal of a later step of a command
also says after how many of its steps the command stopped.

## State mapping

The mapping follows the Home Assistant `sonos` integration.

| Speaker | Reeve |
|---|---|
| `PLAYING` | `playing` |
| `TRANSITIONING` | `buffering` |
| `PAUSED_PLAYBACK`, `STOPPED` with a title | `paused` |
| `PAUSED_PLAYBACK`, `STOPPED` without a title, anything else | `idle` |

The track comes from `GetPositionInfo`. Its URI names the kind of source:

| URI starts with | Source |
|---|---|
| `x-rincon-stream:` | `Line-in`; the title is `Line-in`, and there is no artist, position or duration |
| `x-sonos-htastream:` | `TV`; the title is `TV`, and there is no artist, position or duration |
| `x-sonos-vli:` containing `,airplay:` | `AirPlay` |
| `x-sonos-vli:` containing `,spotify:` | `Spotify Connect` |

Title, artist and album are read from the DIDL-Lite metadata (`dc:title`, `dc:creator`, `upnp:album`). When the
track duration is `0:00:00`, as for a radio stream, they come from `r:streamContent` first: `TYPE=SNG|TITLE …|ARTIST
…|ALBUM …`, or `artist - title`. A metadata title that only repeats the stream's URI is dropped. `RelTime` and
`TrackDuration` are read as `H:MM:SS` in whole seconds; `NOT_IMPLEMENTED` leaves the field empty, and a track with
neither a position nor a duration above zero reports neither.

The play mode from `GetTransportSettings` gives `sonos.shuffle` and `sonos.repeat`: `NORMAL` (off, off),
`REPEAT_ALL` (off, all), `REPEAT_ONE` (off, one), `SHUFFLE_NOREPEAT` (on, off), `SHUFFLE` (on, all),
`SHUFFLE_REPEAT_ONE` (on, one).

## Commands

A command reads the zone group state first, to find the coordinator as it is at that moment, and resolves every
value before it sends the first action. A command with several values sends them in this order: source, volume,
mute, position, transport command.

| Source | Actions on the coordinator |
|---|---|
| `Line-in` | `SetAVTransportURI` to `x-rincon-stream:<coordinator id>` |
| `TV` | `SetAVTransportURI` to `x-sonos-htastream:<coordinator id>:spdif` |
| A radio or line-in favourite, or an audio book | `SetAVTransportURI` to the favourite's URI with its metadata, then `Play` |
| Any other favourite | `RemoveAllTracksFromQueue`, `AddURIToQueue` with the favourite's URI and metadata, `SetAVTransportURI` to `x-rincon-queue:<coordinator id>#0`, `Seek` to track 1, `Play` |

## Testing

`tests/Reeve.Plugins.Sonos.IntegrationTests.Docker` runs the plugin, loaded from its built assembly, against
`simulator/sonos_simulator.py`: a Sonos household simulator in Python that shares no code with the plugin. It serves
the description, the service descriptions, the SOAP actions above and those the Home Assistant integration needs,
the battery page, GENA subscriptions and, with `--ssdp`, SSDP answers. `household.json` is the household the tests
read: a group of two rooms with a bonded subwoofer, a radio stream, a paused battery speaker and an idle amplifier.
With `--own-addresses` it gives every speaker an IP address of its own, each on port 1400, which needs the `NET_ADMIN`
capability in a container. A speaker patched with `transitionReads` answers `TRANSITIONING` that many times after a play
or a track change. The discovery test runs one simulated speaker on the network of the test host, where it answers the
plugin's own multicast search.

The simulator also runs on its own, for the Home Assistant integration or any other client:

```bash
python3 sonos_simulator.py household.json --loopback-base 127.0.0.11 --events
```

`--loopback-base` puts the speakers on consecutive loopback addresses, each on port 1400, which clients that
assume that port need.
