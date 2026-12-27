# Apple TV internals

Configuration, capabilities and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.AppleTv/README.md).

## Connection model

One instance is one Apple TV. Only the replica that holds the instance's connection-ownership lease, whose resource
id is the `deviceId`, connects. The others ask for the lease every 15 s plus up to half of that and report Healthy. On a
single-replica host the plugin always connects.

A session is up to two links that live and die together:

| Link | Transport | Carries |
|---|---|---|
| Companion | One TCP connection, encrypted after HAP pair-verify | Power state, sleep and wake, the app list, launching, keys, text entry, volume, playback commands |
| AirPlay | An RTSP control connection on port 7000, an event channel and a data channel, each encrypted with keys derived from its HAP pair-verify | MRP messages: what plays, playback commands, seeking, shuffle, repeat, volume |

The Companion port is looked up with a unicast mDNS query to the address before every connection, which takes 3 s,
unless `companionPort` is set. When either link closes, the plugin closes the other, reports the device offline and
connects again after about 2 s. A failed attempt is repeated after 15 s, doubling up to 5 min, plus up to 50 % jitter.
The replica keeps the lease while it waits, so the others stay followers and forward to it. A resync cuts the wait
short. A replica that cannot reach the Apple TV therefore keeps it even when another replica could; stop that replica to
hand the Apple TV over.

When Reeve does not take a report, the plugin closes the connection, reports the device offline and tries again like
after a failed attempt.

The AirPlay control connection sends feedback every 2 s, which notices an Apple TV that is gone. The Companion socket
uses TCP keep-alive after 30 s of silence for the instances without AirPlay.

The lease is probed every 30 s, also between attempts, and before the device is reported offline. The lease's own loss
signal acts at once, also while connecting. A lost lease, or a probe that throws, closes both links without reporting
the device offline.

Both sides prove their identity when a link opens, the Apple TV first. A device that cannot prove to be the paired
Apple TV gets nothing from Reeve; the health message says to correct the address, and no problem is raised. For AirPlay
the plugin tells this from a refusal by the text of the library's exception.

A pairing that the Apple TV refuses raises the problem `PAIRING_REFUSED` and makes the instance Unhealthy until a
connection succeeds. AirPlay reports the refusal as status 470, which the library passes on only in the text of an
exception; the plugin matches that text.

A command the Apple TV answers with an error fails as refused; over AirPlay both the sending error and the status of the
app that handles the command count. One it does not answer, or that a stop or a cancelled call cuts off, fails as a
timeout that says it may have been carried out. A key press that is cut off still releases the key. Setting an AirPlay
volume has no answer, so the plugin waits up to 5 s for the volume event, unless the volume has that value already. Any
volume event of that output counts, whatever its value, as in pyatv: a change made with the remote at the same moment
confirms the command too. The volume shown is always the reported one.

Commands run one after another. A typed command resolves every value before it sends the first. A replica without the
lease forwards commands and resyncs to the holder and does not retry them.

## Raw commands

The raw commands are declared as writable unmapped properties without a value, so the host accepts them in
`POST /api/devices/{id}/raw-properties`; `setShuffle` and `setRepeat` only with Now playing. The plugin receives the
property name as the command name and the whole `properties` object as the payload. A request with several properties
arrives as `composite` and is refused.

## Pairing

A pairing lives in the memory of the replica that started it and holds a connection to the Apple TV. It ends when the
setup finishes or is abandoned, and in any case after 10 minutes, because the notice that a setup was abandoned may
reach another replica.

## State

Every message on either link leads to one new state built from both; messages that arrive together lead to one. While
connected the state is also published every 30 s, which moves the position forward.

| Value | Source |
|---|---|
| Power | Companion's system status; the AirPlay device information while Companion does not know it |
| Volume | AirPlay when the output takes an absolute volume, else Companion |
| Everything about what plays | AirPlay |

| MRP playback state | `mediaplayer.state` |
|---|---|
| Playing or seeking | `playing` |
| Paused with an item in the queue | `paused` |
| Interrupted | `buffering` |
| Stopped, or nothing in the queue | `idle` |

Shuffle and repeat are reported only while the player has the command enabled.

The app list is read when the plugin connects and on a resync; the Apple TV sends no event for it. The descriptor is
declared again when the list differs or a volume appears for the first time. The volume then stays declared, because it
comes and goes with the sound output.

## Differences from Home Assistant

- Home Assistant reports `idle` while the player loads, and `paused` when it is stopped or plays at a speed other
  than 1. The plugin reports `buffering`, `idle` and `playing`.
- Home Assistant sends the arrow, select, menu and home keys as MRP events over AirPlay when it is paired. The plugin
  sends every key over Companion, which is always paired.
- Home Assistant's `play_pause` sends a play or pause command chosen from the state. The plugin presses the key.
- Home Assistant sends volume up and down over AirPlay while the output takes an absolute volume. The plugin's keys
  `volumeUp` and `volumeDown` always go over Companion.
- Home Assistant reports `paused` while the player seeks. The plugin reports `playing`.
- Home Assistant counts a playback command as done when the sending succeeded. The plugin also fails when the app that
  handles it reports a failure.
- Playing files and URLs over AirPlay or RAOP, artwork, and the Apple TV 3, HomePod and AirPort Express are not
  ported.

## Protocol library

`AppleTvControlLibrary`, `.Mrp` and `.Discovery` are used unmodified from nuget.org. The plugin works around three
things in version 2.2.9:

- The pairing takes the PIN as a number and loses a leading zero, so the plugin refuses such a PIN and makes the Apple
  TV show another.
- `CompanionApi` raises no event for a volume change that leaves the capabilities unchanged. The plugin listens to
  the protocol itself and reads the volume on every media-control event.
- A plain playback command carries an empty options message, which the plugin removes.

The library has no Companion transport of its own; `CompanionChannel` is the plugin's.

## Tests

The Docker suite runs the plugin against a simulator built from pyatv 0.18.0 and its fake devices, which share no code
with the plugin. The simulator adds the server side of the AirPlay 2 session, so the MRP fake is reached through the
same encrypted channels as on an Apple TV. It reads the 64-bit seed of the data channel as unsigned; the library sends
it as a signed number, and whether tvOS reads both alike is only certain on real hardware.
