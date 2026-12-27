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
documents. A port 80 that refuses, forbids or answers with any other page is passed over in the same way, so a receiver
on port 8080 is found whatever its port 80 does. The name comes from that answer, else from `/goform/formMainZone_MainZoneXml.xml`, else it is the model
name or `Denon AVR`.

## Reading state

| Interface | Requests per reading |
|---|---|
| Command interface | Two POSTs to `/goform/AppCommand.xml`: power, source, volume, mute and sound mode of all zones, then the renamed and the hidden sources. A request carries at most five commands, which is what a receiver accepts. |
| Status documents | `/goform/formMainZone_MainZoneXmlStatus.xml` and `/goform/formMainZone_MainZoneXml.xml` for the main zone, `/goform/formZone2_Zone2XmlStatus.xml` and `/goform/formZone3_Zone3XmlStatus.xml` for the other zones. |

On port 80, while the main zone is on and on a network audio source, `/goform/formNetAudio_StatusXml.xml` is read
too: a first line that starts with `Now Playing` means playing, and the second and third lines are title and artist.

The source list of a zone comes from the zone's `InputSource` list in `Deviceinfo.xml` when the receiver has one,
with the function names mapped to the codes the receiver reports, and otherwise from the `InputFuncList` of the
status documents. Renamed sources carry the receiver's name; a source whose reported code is in neither list is
shown by that code. A change of the list publishes the device and its capability descriptor again.

In the status documents the reported source, volume and mute come from the status document of the zone; the main zone
document adds the power of the zone and the name, and its source is used only when the status document has none, because
newer models put the shown name there. A source hidden in the main zone's list is hidden in every zone.

A volume of `--` is the lowest one and reads as 0. A configured zone whose power is absent or blank does not exist on the
receiver: it is left out, or marked offline when it was there before, and health names it until it is reported again.

Sources renamed to the same name keep their original names. When two default names are equal, the last one is used, which
is the code the receiver reports. The code `NET` shows as the network source, or as `Online Music` on a model that lists
that instead.

A reading that fails, by a connection error, a timeout or an answer that is not the expected document, marks every
zone offline until the next successful one.

## Pushed updates

With `UseTelnet` on, the holder connects to port 23 and listens. A line about power (`PW`, `ZM`, `Z2`, `Z3`),
volume (`MV`, except `MVMAX`), mute (`MU`), source (`SI`), sound mode (`MS`, `MN`) or network audio (`NS`) starts a
reading over HTTP at once; the line itself is not interpreted, so pushed and polled state cannot disagree. Requests
arriving during a reading are served by one more reading. A lost connection is retried every 30 s, and polling
continues meanwhile. A failed reading also closes the telnet connection, because a receiver that lost its power never
closes it itself. The plugin sends nothing over telnet.

## Commands

| Value | Request |
|---|---|
| `mediaplayer.isOn` | `GET /goform/formiPhoneAppPower.xml?<zone>+PowerOn` or `PowerStandby` |
| `mediaplayer.volume` | `GET /goform/formiPhoneAppVolume.xml?<zone>+<dB>`, where dB is the percent minus 80, at most 18.0 |
| `mediaplayer.isMuted` | `GET /goform/formiPhoneAppMute.xml?<zone>+MuteOn` or `MuteOff` |
| `mediaplayer.source` | `GET /goform/formiPhoneAppDirect.xml?SI<code>` in the main zone, `Z2<code>` or `Z3<code>` in the others |
| `mediaplayer.soundMode` | `GET /goform/formiPhoneAppDirect.xml?MS<mode>`; `ALL ZONE STEREO` is `MNZST ON`, and leaving it sends `MNZST OFF` first |
| `mediaplayer.command` | `play`, `pause`, `stop`: `GET /goform/formiPhoneAppDirect.xml?NS9A`, `NS9B`, `NS9C`; `next`, `previous`: `POST /NetAudio/index.put.asp` with `PutNetAudioCommand/CurDown` or `CurUp` |

`<zone>` is 1, 2 or 3. Several values in one command are sent in the order power, source, sound mode, volume, mute,
transport. A command starts a reading, whether it succeeded or not.

## Origin

The source, sound mode and telnet event tables are ported from [denonavr](https://github.com/ol-iver/denonavr)
(MIT), and the state and volume mapping from Home Assistant's `denonavr` integration (Apache-2.0); see
[THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md).

## Assumptions

No recording settles these points; the plugin and the simulator follow denonavr:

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
