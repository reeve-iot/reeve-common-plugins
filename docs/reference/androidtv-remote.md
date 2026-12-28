# Android TV and Google TV internals

Configuration, capabilities and troubleshooting are in the
[plugin README](../../src/Reeve.Plugins.AndroidTvRemote/README.md).

## Connection model

One instance is one TV. Only the replica that holds the instance's connection-ownership lease, whose resource id is
the `deviceId`, connects. The others ask for the lease every 15 s plus up to half of that and report Healthy. On a
host without leases the plugin always connects.

The connection is one TLS connection to port 6466. The TV reports every change on it, so nothing is polled. The plugin
answers the TV's pings and closes a connection on which it hears nothing for 20 s.

| What happened | Next attempt, plus up to 50 % jitter |
|---|---|
| A connection that served for 10 s or longer ended | 2 s |
| An attempt failed, or a connection ended sooner | 2 s, doubling up to 1 min |
| The TV does not accept Reeve, or another TV has the address | 5 min |
| No lease | 15 s |

Every path waits before the next attempt. A resync and a finished repair cut the wait short. The replica keeps the lease
while it waits, so the others stay followers and forward to it.

The lease is probed every 30 s, also between attempts, and before the device is reported offline. Its own loss signal
acts at once, also while connecting. A lost lease, or a probe that throws, closes the connection without reporting the
device offline.

Commands run one after another. A typed command resolves every value before it sends the first. A replica without the
lease forwards commands and resyncs to the holder and does not retry them.

## Raw commands

`sendKey` and `launch` are declared as writable unmapped properties without a value, so the host accepts them in
`POST /api/devices/{id}/raw-properties`, for example `{"properties":{"sendKey":"home"}}`. The plugin receives the
property name as the command name and the whole `properties` object as the payload. A request with several properties
arrives as `composite` and is refused. Both stay published while the TV is in standby, where `launch` is refused.

## Protocol

Both ports speak protobuf messages with a varint length in front, over TLS in which both sides show a self-signed RSA
certificate. The plugin's own definitions are `Protos/pairing.proto` and `Protos/remote.proto`. Unknown fields are
ignored. A message that cannot be read, or whose length is above 256 KiB, ends the connection.

### Pairing, port 6467

Every message carries the version 2 and a status, where 200 is good.

| Step | Plugin sends | TV answers |
|---|---|---|
| Introduction | field 10: service and client name | field 11 |
| Offer | field 20: a hexadecimal code of 6, which the client enters | field 20 |
| Choice | field 30: the same format | field 31, and shows the code |
| Proof | field 40: SHA-256 | field 41 |

The proof is the SHA-256 over the modulus and exponent of the plugin's key, the modulus and exponent of the TV's key,
and the last two bytes of the code. The first byte of the code is the first byte of that digest. The plugin compares
it before it sends anything, which catches a mistyped code while the TV still shows it, except for one in 256. It also
shows that nobody sits between Reeve and the TV, with the same chance of a miss.

Each pairing makes a new 2048-bit key and certificate. After the proof the plugin connects to port 6466 once with it,
to see that the TV accepts it and to learn the certificate the TV shows there, its name and its model. That
certificate is taken as the TV's as it is, also when it is not the one of the pairing port.

### Remote control, port 6466

| Field | Direction | Meaning |
|---|---|---|
| 1 | both | Features as a bit mask, and who the peer is. The TV starts; the plugin answers with the features both know |
| 2 | both | Activation. The TV asks, the plugin answers with the features, and the TV then tells its state |
| 3 | from the TV | An error |
| 8, 9 | from and to the TV | Ping, and the answer with the same value |
| 10 | to the TV | A key: Android key code and 1 for down, 2 for up, 3 for a short press |
| 20 | from the TV | Text input, whose field 1.12 is the package of the app that is open |
| 40 | from the TV | Power |
| 50 | from the TV | Volume: field 6 the highest level, 7 the level, 8 muted |
| 90 | to the TV | A link to open |

The features are 1 ping, 2 keys, 4 text input, 32 power, 64 volume and 512 links. The current app arrives as part of
the text input, which is why `currentApp` makes Reeve a keyboard of the TV.

## Which TV is it

The common name of the TV's certificate looks like `atvremote/…/…/Name/02:00:00:00:00:0A`. The `deviceId` is made from
the address at its end, and from the fingerprint of the certificate when there is none. That text is only a label,
because anybody can write it into a certificate. What counts is the fingerprint saved in `tvFingerprint`: a device
that shows another certificate gets no message. A TV that was reset makes a new certificate and is refused too, until
the instance is edited and paired.

## A TV that forgot Reeve

The TV refuses the plugin's certificate with a TLS alert, during the handshake with TLS 1.2 and right after it with TLS
1.3. When the TV showed the right certificate of its own and then sends the alert, the plugin raises the problem
`PAIRING_REFUSED` and makes the instance Unhealthy until a connection succeeds. A TV that closes without an alert is
reported as offline with a hint, and no problem is raised, because a restarting TV does the same.

The repair `pair-again` first checks that the paired TV is at the address, then shows the code, and saves the new
certificate into the configuration of the instance. A running instance reads the saved certificate after a refusal and
whenever it takes the lease, so a replica that started before the repair uses the new one. The repair wakes the holder
through a resync; when that does not reach it, the holder finds the new certificate at its next attempt.

## Pairing across processes and replicas

The code belongs to an open connection, which only the process that asked for it holds. A setup step that reaches a
process without it, because that process was stopped while idle, replaced, or another replica answers, asks the TV for
a new code and says so. Reeve sends the steps of one setup to one replica while no replica joins or leaves. A pairing
ends when the setup finishes or is abandoned, and in any case after 10 minutes, because the notice that a setup was
abandoned may reach another replica.

## State and commands

The device is online once the TV told its power; the plugin waits up to 2 s more for the volume before it declares the
device. The volume then stays declared while the plugin runs, because it comes and goes with the sound output. A
replica that takes over, or a restarted plugin, declares it again once the TV tells it. While the TV is in standby,
volume, mute and app are left empty.

| Command | How | Waits for the report |
|---|---|---|
| Power | The key `power`, only when the TV told the other state | 10 s |
| Mute | The key `mute`, only when the TV told the other state | 3 s |
| Volume | `volumeUp` or `volumeDown`, one at a time, each after the report of the one before | 3 s each, 20 s in all, and it stops after three presses that change nothing |
| App | Its link, or `market://launch?id=<package>` | 10 s |

When the TV sends an error, the plugin waits 2 s more for the report before the command fails, because an error does not
say which key it belongs to. A key that is held is released before the connection is closed.

What the TV told before standby does not count after it, and neither does what it told during standby, except for the
last second before it reports on. For 10 s after a wake, and until the TV told its volume, mute and volume work with more
care: the plugin waits up to 3 s for the TV's own report and presses a key to hear the volume only when none comes. It
then waits until no report arrived for 1 s before it compares, corrects and compares again. When the reports do not come
to rest within 10 s or contradict the keys, the command ends as one that may have been carried out.

Apps, volume and mute are refused in standby unless the same command switches the TV on; keys and playback commands are
sent.

A TV that moves several levels with one press ends at the first level at or past the wanted one.

## Differences from Home Assistant

- Home Assistant reports a command as done when it was sent. The plugin waits for the TV's report where there is one.
- Home Assistant offers only volume up and down. The plugin also sets a volume, by stepping.
- Home Assistant opens a configured app by its package or its link. The plugin takes both for one app.

## Tests

`tests/Reeve.Plugins.AndroidTvRemote.Simulator` is a stand-in for the TV. It reads and writes the messages byte by
byte and shares no code with the plugin. The tests run it on loopback ports in the test process. It also runs on its
own, on the default ports or on two others, takes commands such as `off`, `volume 20`, `forget`, `away` and `back` on
its standard input and prints the code and every key and link it receives:

```bash
dotnet run --project tests/Reeve.Plugins.AndroidTvRemote.Simulator -- 6466 6467
```

`DocumentedBytesTests` replays the messages of a TV that the public description records, and compares the bytes the
plugin sends with the documented ones.
