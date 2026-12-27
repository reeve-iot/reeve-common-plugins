# Samsung Smart TV internals

Configuration, capabilities and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.SamsungTv/README.md).

## Connection model

One instance is one TV. The replica that holds the instance's connection-ownership lease, whose resource id is the
`deviceId` of the TV, is the only one that talks to it. Every replica asks for the lease in each refresh, every
10 s; a replica that is refused does nothing else and reports Healthy. The holder probes the lease in each refresh;
a lost lease, or a probe that throws, closes the WebSocket and releases the lease without marking the TV offline.
On a single-replica host the plugin always talks to the TV.

A replica without the lease forwards typed commands and `sendKey` to the holder and does not retry them.

A refresh, a command and `sendKey` run one after another, never at once.

## Protocol

The plugin speaks three protocols of a Tizen TV, each written from its description and from what a TV sends; no
code is taken from a client library.

**Device information.** `GET http://<host>:8001/api/v2/` returns JSON. From its `device` member the plugin reads
`id` (or `duid`), `name`, `modelName`, `wifiMac`, `PowerState` and `FrameTVSupport`. A fifth character `H` or `J`
in `modelName` marks a TV that pairs with a PIN.

**Remote control.** A WebSocket at `/api/v2/channels/samsung.remote.control?name=<base64 of "Reeve">&token=<token>`,
`wss` on port 8002 or `ws` on port 8001. The first event decides: `ms.channel.connect` opens the channel and may
carry a new token in `data.token`, `ms.channel.unauthorized` is a refusal, and `ms.channel.timeOut` means nobody
accepted on the screen. Pairing tries port 8002 and then 8001 without a token and stores the port that opened. On
port 8002 pairing accepts any certificate and stores its SHA-256 fingerprint; every later connection accepts that
certificate only.

| Sent | Message |
|---|---|
| A key | `{"method":"ms.remote.control","params":{"Cmd":"Click","DataOfCmd":"KEY_…","Option":"false","TypeOfRemote":"SendRemoteKey"}}`; `Cmd` is `Press` and `Release` for a held key |
| The app list | `{"method":"ms.channel.emit","params":{"event":"ed.installedApp.get","to":"host"}}`, answered by the event `ed.installedApp.get` with `data.data[]` of `appId`, `name` and `app_type` |
| Starting an app | `{"method":"ms.channel.emit","params":{"event":"ed.apps.launch","to":"host","data":{"action_type":…,"appId":…,"metaTag":""}}}` with `DEEP_LINK` for `app_type` 2 and `NATIVE_LAUNCH` otherwise |

The app list is asked once per connection. The first time, the refresh waits up to 3 s for it; an answer that comes
later is used by the next refresh. An `ms.error` event is kept for the diagnostics.

**Volume.** The UPnP description at `upnpLocation` names the RenderingControl service; its control and SCPD URLs
must be on the TV's own address. `GetVolume`, `GetMute`, `SetVolume` and `SetMute` are SOAP 1.1 calls with
`InstanceID` 0 and channel `Master`. The plugin polls these in each refresh and subscribes to no events, so a
volume changed with the remote control shows within 10 s.

**Wake-on-LAN.** One UDP packet of 102 bytes to port 9: six bytes `FF` and sixteen times the hardware address.

## State

Each refresh publishes the whole state: `isOn`, `state` (`on` or `off`) and, while the TV is on and the volume
service answered, `volume` and `isMuted`. A TV that is off publishes neither. The descriptor is published again when
the list of sources or the presence of the volume service changes.

A typed command resolves every value before it sends the first: an unknown source, or a volume without the volume
service, refuses the whole command. The values are then sent in the order power, playback key, volume, mute,
source, and a refresh follows.

## Failure handling

| Case | Behaviour |
|---|---|
| The device information does not answer | The TV is off. It stays online |
| The WebSocket does not open while the TV is on | The state is still published; a key fails with "does not answer" |
| `ms.channel.unauthorized` at runtime, or another certificate than the stored one | The TV goes offline, the problem `PAIRING_REFUSED` is raised with the reason and the health is Degraded. No further attempt until the instance restarts |
| The TV gives a new token | It is used at once and saved with the `settings` permission; without it a warning is logged |
| The volume service fails | Volume and mute are absent from that refresh |
| The WebSocket breaks while a key is sent | The command fails and says that the key may not have arrived; nothing is sent twice |

## Tests

`tests/Reeve.Plugins.SamsungTv.IntegrationTests.Docker/simulator` holds a simulated TV in Python, which shares no
code with the plugin. It serves the device information, the remote control on ports 8001 and 8002 with pairing and
tokens, the UPnP volume service with events, and a Wake-on-LAN listener. A fourth port, 8099, is not part of a TV:
`GET /state` tells a test what the TV received, `POST /settings` presses what a person would press (accept or
decline, power, volume) and chooses the kind of TV (with or without tokens, `PowerState`, Frame, app list, UPnP),
and `POST /reset` starts over.

The scenarios in `tests/Reeve.Plugins.SamsungTv.Tests/Scenarios` run every flow and command of the plugin against a
simulated TV. They run twice: in the Docker suite against the Python simulator, and in the unit tests against
`InProcessTv`, a second TV written in C# on loopback ports, which needs no Docker. A scenario waits for what it
asserts on the TV instead of sleeping, because a key the plugin has sent may not have arrived yet.
