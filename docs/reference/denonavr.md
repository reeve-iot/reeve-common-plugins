# Denon and Marantz AV receiver internals

Configuration, capabilities and troubleshooting are in the
[plugin README](../../src/Reeve.Plugins.DenonAvr/README.md).

## Connection model

One instance serves one receiver. The receiver is read by one replica only: the one holding the instance's
connection-ownership lease, whose resource id is `receiver`. A replica refused the lease retries every 10–15 s
until it wins it. The holder probes the lease every 30 s; a lost lease, or a probe that throws, stops the poll loop
and the telnet connection and releases the lease without marking the zones offline, and puts the receiver back on
the retry schedule. A replica without the lease forwards commands and resyncs to the holder and retries none of
them. On a single-replica host the plugin always reads the receiver.

## Finding the interface

On the first reading, and again after every failed one until it succeeds, the plugin asks for
`/goform/Deviceinfo.xml` on port 80 and then on port 8080. The first port that answers with a `Device_Info` document
of a receiver with the command interface is used: one whose `CommApiVers` is 0210, 0220, 0250, 0300 or 0301, or
whose model name is a known one. When neither port answers at all the reading fails; when neither qualifies the
receiver is taken as an older one on port 80.

A receiver with the command interface is then asked for `GetFriendlyName` through `/goform/AppCommand.xml`. When it
answers, state is read through that interface; otherwise, and for an older receiver, state is read from the status
documents. When port 80 does not answer and port 8080 answers with something else, the reading fails and names that
port. A port 80 that refuses, forbids or answers with any other page is passed over in the same way, so a receiver on
port 8080 is found whatever its port 80 does. The name comes from that answer, else from
`/goform/formMainZone_MainZoneXml.xml`, else it is the model name or `Denon AVR`.

## Knowing the receiver

The `MacAddress` of `Deviceinfo.xml` is the receiver's identity. The instance keeps the first one it reads until it is
restarted, also through outages and a lost lease on the same replica. After every reading, before its state is
published, and before a command, the plugin reads `Deviceinfo.xml` again and compares. Commands within one second of a
successful check share it, so dragging the volume does not fetch the document for each step; a failed command or
reading ends that second early. When another receiver answers, nothing is sent or published, the zones go offline, and
health names both receivers. Restarting the instance accepts the new one, which then takes over the device entries
`main`, `zone2` and `zone3`.

What this does not cover:

- A receiver without `Deviceinfo.xml` (the status documents only) has no identity in what the plugin reads. Before a
  command the plugin checks, with the same second of reuse, that a receiver's main zone document answers, but any
  receiver that takes the address and serves that document is controlled as the same one, also one that has a MAC
  address.
- An empty `MacAddress` counts as no identity.
- The identity is not stored. After a restart, or on another replica that takes over, the receiver that answers first
  is accepted.
- For up to one second after a check, and the time of the request itself, the address could change hands unnoticed.

XML is read without document type definitions and up to 1 MiB.

## Reading state

| Interface | Requests per reading |
|---|---|
| Command interface | `/goform/Deviceinfo.xml` for the identity and the source list, and two POSTs to `/goform/AppCommand.xml`: power, source, volume, mute and sound mode of all zones, then the renamed and the hidden sources. A request carries at most five commands, which is what a receiver accepts. |
| Status documents | `/goform/Deviceinfo.xml` on the models that have it, `/goform/formMainZone_MainZoneXmlStatus.xml` and `/goform/formMainZone_MainZoneXml.xml` for the main zone, `/goform/formZone2_Zone2XmlStatus.xml` and `/goform/formZone3_Zone3XmlStatus.xml` for the other zones. |

On port 80, while the main zone is on and on a network audio source, `/goform/formNetAudio_StatusXml.xml` is read
too: a first line that starts with `Now Playing` means playing, and the second and third lines are title and artist.

The source list of a zone comes from the zone's `InputSource` list in `Deviceinfo.xml` when the receiver has one,
with the function names mapped to the codes the receiver reports, and otherwise from the `InputFuncList` of the
status documents. Renamed sources carry the receiver's name; a source whose reported code is in neither list is
shown by that code. A change of the list publishes the device and its capability descriptor again.

In the status documents the reported source, volume and mute come from the status document of the zone; the main zone
document adds the power of the zone and the name, and its source is used only when the status document has none, because
newer models put the shown name there. A source hidden in the main zone's list is hidden in every zone.

A volume of `--` is the lowest one and reads as 0. A configured zone whose power is absent or blank does not exist on
the receiver: it is left out, or marked offline when it was there before, and health names it until it is reported
again.

Sources renamed to the same name keep their original names. When two default names are equal, the last one is used,
which is the code the receiver reports. The code `NET` shows as the network source, or as `Online Music` on a model
that lists that instead.

A reading that fails, by a connection error, a timeout or an answer that is not the expected document, marks every zone
offline until the next successful one. An offline event that the host does not accept is sent again after the next
failed reading.

## Pushed updates

With `UseTelnet` on, the holder connects to port 23 and listens. A line about power (`PW`, `ZM`, `Z2`, `Z3`), volume
(`MV`, except `MVMAX`), mute (`MU`), source (`SI`), sound mode (`MS`, `MN`) or network audio (`NSE`, only its status,
title and artist lines) starts a reading over HTTP, at once when the last one began more than a second ago and
otherwise after that second; the line itself is not interpreted, so pushed and polled state cannot disagree. Requests
arriving during a reading are served by one more reading. A lost connection is retried every 30 s, and polling
continues meanwhile. A failed reading also closes the telnet connection, because a receiver that lost its power never
closes it itself. A repeated power, status, title or artist line starts none. After 30 s without a line the plugin
sends the power query `PW?`, as denonavr does, and after another 30 s without an answer it closes the connection and
opens a new one 30 s later, so replacing a dead connection takes up to about 90 s. It sends nothing else over telnet.

## Commands

| Value | Request |
|---|---|
| `mediaplayer.isOn` | `GET /goform/formiPhoneAppPower.xml?<zone>+PowerOn` or `PowerStandby` |
| `mediaplayer.volume` | `GET /goform/formiPhoneAppVolume.xml?<zone>+<dB>`, where dB is the percent minus 80, at most 18.0 |
| `mediaplayer.isMuted` | `GET /goform/formiPhoneAppMute.xml?<zone>+MuteOn` or `MuteOff` |
| `mediaplayer.source` | `GET /goform/formiPhoneAppDirect.xml?SI<code>` in the main zone, `Z2<code>` or `Z3<code>` in the others |
| `mediaplayer.soundMode` | `GET /goform/formiPhoneAppDirect.xml?MS<mode>`; `ALL ZONE STEREO` is `MNZST ON`, and leaving it sends `MNZST OFF` first |
| `mediaplayer.command` | `play`, `pause`, `stop`: `GET /goform/formiPhoneAppDirect.xml?NS9A`, `NS9B`, `NS9C`; `next`, `previous`: `POST /NetAudio/index.put.asp` with `PutNetAudioCommand/CurDown` or `CurUp` |

A receiver acknowledges nothing: its protocol sends an event only when a value changes and an answer only to a query.
So the plugin reads power, source, volume and mute of the zone back over HTTP, at once and then every 500 ms, for up
to 3 s, or 10 s when the command, or one sent within the last 10 s, switches the zone on. All commands waiting for a
zone share these reads, and a newer command for the same value ends the wait of the older one. A volume within 0.5 dB
counts, and for a network audio source any network audio source. A value that the zone showed, or Reeve sent, before
the command counts only after it stood for 3 s, when Reeve sent another value for it within the window; once that
other value was seen, it counts at once. A value the receiver does not report is not checked, and neither are the
other values of a command that switches the zone off. When the last reading says that the zone is in standby and the
command does not switch its power, the zone is read again first, and nothing is sent while it is off, unless Reeve
switched it on within the last 10 s.

A reading that fails does not decide: the plugin reads on until the window ends, and the last reading decides, which
starts after the end of the window. After a reading that got no answer within the request timeout it starts no other.
When a receiver that was switched off cannot be reached at the end, it has left the network and counts as off, unless
Reeve switched it on within the last 10 s and the last reading still showed it in standby.

| Reported at the end | Result |
|---|---|
| the value from before the command | `TimeoutException`: sent but not confirmed |
| another value | `InvalidOperationException` that names it |
| the status cannot be read | `TimeoutException`: sent but not confirmed |

A receiver also ignores a sound mode it does not support. So for a sound mode that can be checked the plugin reads the
sound mode, power and source just before sending it and again afterwards, every 500 ms for up to 3 s (10 s when the
zone is being switched on), and takes the command as carried out when the report names the requested mode or differs
from the one before. That holds only when nothing else changes the report. When the command also carries power or a
source, the plugin reads them before the first step to see whether they are new; when this reading fails, they count
as new. The report has to name the mode or its family for one second while it shows the new values, otherwise the
command fails as sent but not confirmed, in these cases: a power or source value that is new, or that Reeve sent
within the last 10 s (power, or a source with a power on) or 3 s (source); power or source changing while the plugin
waits; a playback command; `MNZST OFF` sent first; a power off that Reeve sent within the last 10 s. When the zone
does not show a source sent before, the failure names that source. When the sound mode could not be read beforehand,
the report has to name the mode too. `AUTO`, `STANDARD`, `MOVIE`, `MUSIC`, `GAME` and `ALL ZONE STEREO` are not
checked. An unchanged report that names the family of `DOLBY DIGITAL` (`DOLBY`, `DSUR`), `DTS SURROUND` (`DTS`,
`NEURAL:X`, `NERUAL:X`, `NEO:`, `VIRTUAL:X`), `VIRTUAL`, `DIRECT` or `PURE DIRECT` (`PURE`) counts too. A failure
names standby as the cause when the last report shows the main zone in standby, and a plugin stop during the reading
reports the mode as sent but not confirmed.

`<zone>` is 1, 2 or 3. Several values in one command are sent in the order power, source, volume, mute, transport,
sound mode. A command starts a reading, whether it succeeded or not.

A command is refused without being sent while the receiver is offline, or when the check described in
[Knowing the receiver](#knowing-the-receiver) fails. So a command can no longer reach another device between a change at
the address and the first failed reading, except within the second for which a check is reused.

Any success status of a command counts, as in denonavr, except the receiver's own `Document Error` page. A refusal, a
receiver that cannot be reached and a command stopped because this replica lost the lease say how many steps were sent.
A timeout, or a connection that breaks before the answer, says that the command may have been executed.

## Origin

The source, sound mode and telnet event tables are ported from [denonavr](https://github.com/ol-iver/denonavr)
(MIT), and the state and volume mapping from Home Assistant's `denonavr` integration (Apache-2.0); see
[THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md).

## Taken from denonavr

On these points the plugin and the simulator follow denonavr:

- `formiPhoneAppPower.xml?1+PowerStandby` puts only the main zone into standby. denonavr uses it as the counterpart of
  the telnet command `ZMOFF`, and the same URL with 2 and 3 for the other zones. A receiver that goes into standby as a
  whole is reported correctly all the same, because every zone is read after a command.
- The recordings show `GetAllZoneSource` answering a network source with `NET` or, on one model, with `Internet Radio`.
  The other names (`Media Server`, `Favorites`, `Flickr`, `Spotify`) and their telnet codes come from denonavr's tables.

## Tests

The unit tests replay responses recorded from an AVC-X3700H, an SR6012, an AVR-X4100W, an AVR-X2100W, an AVR-3312, an
M-CR603 and an M-CR510, taken from denonavr's test data. The Docker suite runs the plugin against
`tests/Reeve.Plugins.DenonAvr.IntegrationTests.Docker/simulator/denon_avr_simulator.py`, a stateful receiver with
the HTTP documents, the command URLs, the telnet port and a control port that acts as the front panel. The simulator
is written in Python from the protocol and the recorded responses and shares no code with the plugin. It also runs
on its own, for example to compare the plugin with Home Assistant against the same receiver:

```bash
python3 tests/Reeve.Plugins.DenonAvr.IntegrationTests.Docker/simulator/denon_avr_simulator.py \
    --family avr-x-2016 --zones 2 --bind 127.0.0.2
```

`--family` is `avr-x-2016` (port 8080), `avr-x` (port 80, command interface) or `avr` (port 80, status documents).
The default ports are the receiver's own, 80 or 8080 and 23, which need root outside a container.
