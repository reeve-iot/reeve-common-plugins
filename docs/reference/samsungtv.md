# Samsung Smart TV internals

Configuration, capabilities and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.SamsungTv/README.md).

## Connection model

One instance is one TV. The replica that holds the instance's connection-ownership lease, whose resource id is the
`deviceId` of the TV, is the only one that talks to it. A replica without the lease asks for it every 10 to
15 s, a random interval, does nothing else and reports Healthy. The holder probes the lease in each refresh, every
10 s; a lost lease, or a probe that throws, closes the WebSocket and releases the lease without marking the TV
offline, and the replica forgets what it had learned. A replica that gets the lease reads the token from the settings
store first, because the last holder may have saved a new one.
On a single-replica host the plugin always talks to the TV.

A replica without the lease forwards typed commands, `sendKey` and a resync to the holder and does not retry them. A
command that waited while the lease was lost is forwarded too. The command path takes and releases no lease.

A refresh, a command and `sendKey` run one after another, never at once. A stop cancels the one that is running, waits
for it to end, then closes the WebSocket and releases the lease; commands are refused from then on.

A pairing runs on the replica that got the address. A poll that reaches another replica is answered with "not yet", so
that the next one can reach the right replica.

## Raw commands

`sendKey` is declared as a writable unmapped property without a value, so the host accepts it in
`POST /api/devices/{id}/raw-properties`, for example `{"properties":{"sendKey":"KEY_HOME"}}`. The plugin receives the
property name as the command name and the whole `properties` object as the payload. A request with several properties
arrives as `composite` and is refused.

## Protocol

The plugin speaks three protocols of a Tizen TV, each written from its description and from what a TV sends; no
code is taken from a client library.

**Device information.** `GET http://<host>:8001/api/v2/` returns JSON. From its `device` member the plugin reads
`id` (or `duid`), `name`, `modelName`, `wifiMac`, `PowerState` and `FrameTVSupport`. A fifth character `H` or `J`
in `modelName` marks a TV that pairs with a PIN.

**Remote control.** A WebSocket at `/api/v2/channels/samsung.remote.control?name=<base64 of "Reeve">&token=<token>`,
`wss` on port 8002 or `ws` on port 8001. The first event decides: `ms.channel.connect` opens the channel and may
carry a new token in `data.token`, `ms.channel.unauthorized` is a refusal, and `ms.channel.timeOut` means nobody
accepted on the screen. Pairing tries port 8002 without a token, and then 8001
unless the TV tells `TokenAuthSupport`, and stores the port that opened. The proxy of the process is not used. On
port 8002 the plugin accepts any certificate. The WebSocket is pinged every 20 s and dropped when the TV does not
answer for 20 s, so a TV that lost its power does not count as on.

| Sent | Message |
|---|---|
| A key | `{"method":"ms.remote.control","params":{"Cmd":"Click","DataOfCmd":"KEY_…","Option":"false","TypeOfRemote":"SendRemoteKey"}}`; `Cmd` is `Press` and `Release` for a held key |
| The app list | `{"method":"ms.channel.emit","params":{"event":"ed.installedApp.get","to":"host"}}`, answered by the event `ed.installedApp.get` with `data.data[]` of `appId` and `name` |
| Starting an app | `{"method":"ms.channel.emit","params":{"event":"ed.apps.launch","to":"host","data":{"action_type":"DEEP_LINK","appId":…,"metaTag":""}}}`, the message observed from Home Assistant for every app |

The app list is asked once per connection, and in every refresh until the descriptor is published. The first time, the
refresh waits up to 3 s for it; an answer that comes later is used by the next refresh. An `ms.error` event is
kept for the diagnostics.

**Volume.** The UPnP description at `upnpLocation` names the RenderingControl service; its control and SCPD URLs
must be on the TV's own address. `GetVolume`, `GetMute`, `SetVolume` and `SetMute` are SOAP 1.1 calls with
`InstanceID` 0 and channel `Master`. The plugin polls these in each refresh and subscribes to no events, so a
volume changed with the remote control shows within 10 s.

**Wake-on-LAN.** One UDP packet of 102 bytes to port 9: six bytes `FF` and sixteen times the hardware address.

## State

Each refresh publishes the whole state: `isOn`, `state` (`on` or `off`) and, while the TV is on and the volume
service answered, `volume` and `isMuted`. A TV that is off publishes neither. The descriptor is published again when
the list of sources or the presence of the volume service changes. A replica publishes no descriptor before the TV
has told both its volume service and its apps, because it would replace the complete one. What a TV that is on and
connected has not told after 2 min is taken as absent. The state is published meanwhile.

A typed command resolves every value before it sends the first: an unknown source, or a volume without the volume
service, refuses the whole command, and so does a power change together with anything else. The values are then sent
in the order power, playback key, volume, mute, source, and a refresh follows.

## Failure handling

| Case | Behaviour |
|---|---|
| Nothing answers for the device information | The TV is off. It stays online |
| The device information fails while the WebSocket is open | The TV is on, and keys and apps use the open WebSocket. A TV that loses its power without closing the WebSocket therefore shows as on for up to a minute, until the ping fails, and a key sent in that time is lost or arrives late without an error. Volume and mute are refused, because they go to the address and not over that connection |
| The device information answers with an error or something else, and no WebSocket is open | It is not known what answers. No state is published, every command fails, the health is Degraded |
| The WebSocket does not open while the TV is on | The state is still published, a key fails with "does not answer" and the health is Degraded |
| Nobody accepts on the screen, `ms.channel.timeOut` or no answer, while `PowerState` is `on` | The state is still published, the problem `NOT_LET_IN` is raised and the health is Degraded. The TV is asked again after 5 min, on a command, or once it was off |
| The same on a TV without `PowerState` | The TV counts as off, as a TV that sleeps answers this way too, and the health says both. It is asked again after 5 min, on a command that needs the TV to be on, at every refresh for 2 min after Reeve sent a Wake-on-LAN packet, or once it did not answer. A TV that was asleep and is switched on with its own remote control can therefore show as off for up to 5 min. Switching it off fails, because it may be on |
| The device information tells another hardware address than the paired TV, or no usable one and another or no `id`; zeros count as none | The TV counts as off, the health is Degraded, nothing is sent |
| A Frame TV closes the WebSocket before the 40th press | No more presses and no new WebSocket. The device information is read once: standby or no answer means that it is off, anything else fails the command, because the TV may still be on |
| The remote control of a TV without `PowerState` does not open although the device information answers | The TV counts as off, and the health says that it sleeps or that the port is blocked. Switching it off fails, because it may be on |
| The stored configuration belongs to another TV, because the instance was just edited | Its token is not used, and a new token is not saved over it |
| A command | The device information is read first. In standby the key fails and no WebSocket is opened, because opening one switches some TVs on |
| `ms.channel.unauthorized` at runtime | The TV goes offline, the problem `PAIRING_REFUSED` is raised and the health is Degraded. No further attempt until the instance restarts |
| The TV gives a new token | It is used at once and saved with the `settings` permission; without it a warning is logged |
| The volume service fails | Volume and mute are absent from that refresh |
| The WebSocket breaks while a key is sent | The command fails and says that the key may not have arrived; nothing is sent twice |

## Tests

`tests/Reeve.Plugins.SamsungTv.IntegrationTests.Docker/simulator` holds a simulated TV in Python, which shares no
code with the plugin. It serves the device information, the remote control on ports 8001 and 8002 with pairing and
tokens, the UPnP volume service with events, and a Wake-on-LAN listener. A fourth port, 8099, is not part of a TV:
`GET /state` tells a test what the TV received, `POST /settings` presses what a person would press (accept or
decline, power, volume) and chooses the kind of TV (with or without tokens, `PowerState`, Frame, app list, UPnP),
and `POST /reset` starts over. `GET /state?wait=keys&count=2` answers once the TV has received that many. The simulated
Frame TV switches off after 30 presses of power before the release; the real number is not known.

The scenarios in `tests/Reeve.Plugins.SamsungTv.Tests/Scenarios` run every flow and command of the plugin against a
simulated TV. They run twice: in the Docker suite against the Python simulator, and in the unit tests against
`InProcessTv`, a second TV written in C# on loopback ports, which needs no Docker. A scenario waits for the TV
to tell that it received a key instead of sleeping, because a key the plugin has sent may not have arrived yet.
