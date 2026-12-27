# Broadlink internals

Configuration, supported devices and troubleshooting are in the
[plugin README](../../src/Reeve.Plugins.Broadlink/README.md).

## Connection model

Only one replica talks to the device of an instance: the one holding that instance's connection-ownership lease on
`<address>:<port>`. The other replicas retry the acquire every 15 s plus up to 7.5 s of jitter and report Healthy
as followers. On a single-replica host the plugin always connects.

The holder probes the lease before every poll, and between polls it reacts to the lease's own loss signal at once; a
probe that throws counts as lost. Losing the lease closes the socket and stops publishing without marking the device
offline, since the new holder publishes it. The old holder then waits like any follower before it asks for the lease
again. Stop closes the socket and releases the lease.

A command that reaches a follower is forwarded to the holder and is not retried. The steps of the learn and delete
actions run on whichever replica serves the request and reach the device the same way, so the holder alone listens,
stores the code and announces the changed device. The backend passes only a reason code from the holder back, and the
follower turns it into the instruction for the step. The commands behind these actions are refused when they arrive as
a device command. The holder writes the audit entry where it changes the codes, so a confirmation lost on the way to the
follower costs no entry. When the audit store itself refuses the entry, the change stands and the holder logs an error. A resync takes the same path: the holder reads the device and
announces it again without waiting for the next poll.

## Protocol

The device listens on UDP. Every exchange is one request datagram and one reply; the device never speaks first.

1. **Hello.** A 48-byte unencrypted packet. The reply carries the product id, the MAC address, the device's name
   and whether it is locked. The plugin picks the device family from the product id.
2. **Authentication.** An encrypted request under the protocol's fixed initial key. The reply carries a session id
   and a session key, which every later request uses.
3. **Commands.** A 56-byte header (product id, command, a counter, the MAC address, the session id, a checksum of
   the payload and one of the whole packet) followed by the payload, encrypted with AES-128 in CBC mode under the
   session key and the protocol's fixed initialisation vector, zero-padded to whole blocks.

A request is sent again every second until a reply arrives or 5 s have passed. A reply is taken when its checksum
holds and its counter is the request's, or one this session has not used lately, so a late answer to an earlier
request is dropped. A reply that says the session is no longer valid makes the plugin say hello again, on a socket of
its own, authenticate again and repeat the request once. A device that takes over the address rejects the old session
the same way, so when the hello names another MAC address or product id, the request is not repeated and the plugin
connects afresh.

At least every two minutes the plugin also sends the protocol's ping packet. Some firmware restarts the device when it
cannot reach the manufacturer's cloud, and the ping feeds that watchdog. The packet goes out before a poll when the
next poll would come too late, which is why the poll interval is limited to 120 s. It uses a socket of its own, so
an answer to it is never taken for the reply to a request. With the packet the plugin says hello again and checks that
the same device still answers, and reports the device online again in case something else marked it offline.

The payload differs by family: a fixed 16-byte layout for the SP2, SP3 and MP1 families, a framed JSON document for
the SP4 and BG1 families, and a command number with data for the remotes. The MP1S and SP3S report their meter as
packed decimal digits; a byte that is not two decimal digits is refused rather than guessed.

## State mapping

| Reading | Canonical member | Notes |
|---|---|---|
| Socket state | `OutletDevice.Channels[n].IsOn` | Channels are numbered from 1. |
| Power, voltage, current | `PowerSpec.Power`, `Voltage`, `Current` | In W, V and A as the device reports them. |
| Total consumption | `PowerSpec.Energy` | The device reports kWh; the canonical unit is Wh. |
| SP4B overload current | unmapped `broadlink.overload` | |
| Temperature, humidity | `SensorDevice.Temperature`, `Humidity` | |
| A2 particles | `SensorDevice.Pm1`, `Pm25`, `Pm10` | |
| A1 light, air quality, noise | unmapped `broadlink.light`, `broadlink.air_quality`, `broadlink.noise` | A level outside the known ones reads as absent. |

A measurement is declared when the device first reports it, and the device is announced again when that set grows.
An SP4B reports −1 for a meter it does not have, and an RM4 reports 0 for temperature and humidity while no sensor
cable is plugged in; neither is declared until a real value arrives. Once declared, a 0 next to a real value is
published as 0, and 0 for both means the cable was unplugged and reads as absent.

Some RM pro firmware occasionally answers −7 °C. A first reading of −7 is published as absent, and a −7 that is
more than 3 °C away from the previous reading is replaced by that previous reading.

Each reading is stamped with the time it was received, which is safe because only the lease holder reads.

## Codes

Learned codes are kept in the plugin's object storage under `codes/<instance id>`, as one JSON document that maps
each name to the code in base64. It is stored encrypted, since a radio code can open a gate. The holder loads it when it
connects and rewrites it whole on every change.

A code is the packet the device returned when it learned it, and it is sent back unchanged. One correction is made
at learning time: an RM4 pro sometimes starts a radio capture in the middle of a pulse, which shifts every timing
by one place. A capture whose long gaps all sit where pulses belong loses its first timing.

A remote stops listening on its own after a while without saying so. A capture step that hears nothing puts it back
into learning mode, for radio on the frequency that was chosen or found. The holder keeps that frequency in memory
only, so after a change of holder the flow must be started again.

## Failure handling

| Event | Behaviour |
|---|---|
| No reply within 5 s, or a malformed reply | Device offline, Degraded, reconnect with exponential backoff from 2 s up to 60 s plus jitter |
| The device refuses authentication | Degraded with the unlock instruction; retried with the same backoff |
| Unknown or unsupported product id | NotConfigured naming the product id or model; nothing is announced |
| Device off while a replica starts or takes over | The device served last, kept under `device/<instance id>`, is marked offline; without the `storage` permission it keeps its last state |
| Session no longer valid | Say hello and authenticate again and repeat the request once; the device stays online |
| Another device answers at the address | The first device goes offline, a command under way is refused, and the other device is announced as itself at once. A device that accepts the session of the first one is noticed only with the next watchdog packet, within two minutes; until then commands reach it and its readings appear under the first device |
| Two instances whose addresses were swapped while Reeve was stopped | Each marks the device it served last offline; the instance that serves it now reports it online again within two minutes |
| Command for several sockets that fails halfway | The message says how many sockets had already switched, and the device is read again at once |
| Lease lost | Socket closed, no offline event, the replica follows |
| Command while disconnected | Refused: nothing was sent |
| Command the device does not confirm, or one cut off by a stop or a lost lease | `TimeoutException`: it may have been executed |
| Command for another device than the one that answers at the address | Refused: nothing was sent |
| Radio code for a remote without a radio | Refused: nothing was sent |
| Command with an unknown key or a socket the device lacks | Refused before anything is sent |

## Testing against the simulator

`tests/Reeve.Plugins.Broadlink.Simulator` plays the device side of the protocol for every supported family over
real UDP sockets. It shares no code with the plugin, so a mistake in one is not confirmed by the other. The unit
tests run the plugin against it on loopback. Run on its own, it serves a set of devices for other clients:

```bash
dotnet run --project tests/Reeve.Plugins.Broadlink.Simulator -c Release -- 80 sp4b@127.0.0.11 rm4pro@127.0.0.12 --auto-learn
```

With `--auto-learn` a remote hears a fixed code as soon as it is asked to learn. Binding port 80 needs the right to
bind a low port.
