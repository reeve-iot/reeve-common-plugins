# Samsung Smart TV

Controls one Samsung Smart TV directly over the home network, without the cloud: power, volume, mute, apps,
playback keys and the keys of the remote control. One instance of the plugin is one TV, shown in Reeve as a media
player.

It ports the behaviour of the Home Assistant integration `samsungtv` (Apache-2.0). The protocol of the TV is
implemented in the plugin itself; no client library is shipped.

## Requirements

- A Samsung TV with Tizen from 2016 or later, which serves its remote control over a WebSocket on port 8002 (TLS,
  with a token) or 8001. TVs from 2014 and 2015 (H and J models, paired with a PIN over an encrypted protocol) and
  older TVs (port 55000) are refused when they are paired.
- The Reeve backend reaches the TV on ports 8001 and 8002, and on port 9197 for volume and mute.
- For switching on: Wake-on-LAN reaches the TV, see [Switching on](#switching-on).
- A Reeve host with Reeve SDK 1.16.0 support.

## Installation

Install **Samsung Smart TV** from the plugin marketplace in Reeve, where the official index lists it, then add an
instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/samsungtv`.

The plugin registers an SSDP matcher for `urn:samsung.com:device:RemoteControlReceiver:1`, so Reeve's own discovery
suggests it for a TV it finds and fills in the address.

## Configuration

Turn the TV on and enter its address. The TV then asks on its screen whether Reeve may control it, and somebody
accepts with its remote control. That gives the plugin a token, which Reeve stores as a secret. The setup waits up to
two minutes for the answer.

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `host` | Text | yes | | The IP address or name of the TV. Give it a fixed one in the router. An IPv4 address is four plain decimal numbers; `010.0.0.1`, `127.1` or `2130706433` are refused, because they are read as another address than they look like. A multicast, broadcast or unspecified address is refused too. |
| `wakeAddress` | Text | no | `255.255.255.255` | Where the Wake-on-LAN packet goes, an IPv4 address written the same way: of the TV, or a broadcast address. |
| `upnpLocation` | Text | no | `http://<host>:9197/dmr` | The UPnP description with the TV's RenderingControl service, an `http` URL on the TV's own address. `none` turns volume and mute off. |

Pairing fills in the rest: `port` (8002 or 8001), `token`, `deviceId`, `name`, `model` and `mac`, which the TV tells.

Editing the instance pairs the TV again. Do that when the address changes or the TV does not accept Reeve any more.

## Permissions

| Permission | Why |
|---|---|
| `http.outbound` (required) | to read the device information of the TV and to call its UPnP volume service |
| `settings` (optional) | to save a new token when the TV gives one after it asked again on its screen, and to read it on the replica that takes the TV over |

The host list is `*`: the pairing runs before an instance exists, so the address of the TV is not known from a
configuration field then. The remote control itself is a WebSocket the plugin opens, which needs no permission.

## The device

| Member of the media player | Samsung TV |
|---|---|
| `mediaplayer.isOn` | Off presses the power key, and does nothing when the TV is in standby or does not answer at all. It fails when the TV answers but Reeve cannot tell that it is off: it does not let Reeve in, its remote control does not open, it drops the connection too early, or it cannot be told to be the paired TV. On sends Wake-on-LAN, and fails when the TV is off and told no hardware address |
| `mediaplayer.state` | `on` or `off`. The TV does not tell whether something plays. A Frame TV in Art mode counts as on; Art mode is not reported |
| `mediaplayer.volume` | 0 to 100, over UPnP RenderingControl, scaled to the maximum the TV declares |
| `mediaplayer.isMuted` | Over UPnP RenderingControl |
| `mediaplayer.source` | `TV`, `HDMI` and the installed apps by name. Write-only: the TV does not tell which one is shown |
| `mediaplayer.command` | `play`, `pause` and `stop` press those keys; `next` and `previous` press channel up and down |

Volume and mute are offered once the TV has answered on its UPnP port. The
apps are those the TV lists when the plugin connects; a TV that does not answer the request offers `TV` and `HDMI`
only. After a start, Reeve keeps what it knew about the TV until the TV has told both its volume and its apps. A TV that
is on and lets Reeve in but does not tell one of them for two minutes is taken as not having it.

Send a power change on its own: a command that switches the TV on or off together with another value is refused, and
nothing of it is sent.

The raw command `sendKey` presses any key of the remote control, for everything a media player in Reeve has no
member for (the menu, the arrows, the digits of a channel, volume steps). It is a writable vendor property of the TV:
set it under the device's unmapped properties, or through the API:

```http
POST /api/devices/{deviceId}/raw-properties
Content-Type: application/json

{"properties":{"sendKey":"KEY_HOME"}}
```

The value is one key, `{"key":"KEY_HOME"}`, or `{"keys":["KEY_1","KEY_2","KEY_ENTER"]}` with at most 32 keys,
pressed 300 ms apart. A key is `KEY_` followed by capitals, digits and underscores; which keys a model knows differs.
Send `sendKey` on its own: a request with more than one property is refused. The object forms need the API: the text
field of the UI and the *Set Raw Device Property* workflow block send text, which is taken as one key name.

## A TV that is off

A TV that is off stays online in Reeve and shows as off, so that it can be switched on. The instance is healthy,
and its health says that the TV does not answer or is in standby. The plugin asks the TV every 10 seconds; every
command but switching on fails until it is on, with a message that says so.

A TV that tells its `PowerState` is on when that says `on`. A TV that does not tell it is on while its remote
control accepts a connection. When such a TV sleeps but still answers, and is then switched on with its own remote
control, it can show as off for up to five minutes.

A TV that loses its power without closing its connection shows as on for up to a minute. A key sent in that time is lost
or arrives late, without an error.

For 15 seconds after switching off, the TV counts as off and takes no key, because a key pressed while it shuts
down would switch it on again. A Frame TV is switched off by 40 presses of the power key within four seconds and one
release, as Home Assistant does it, because a single press, short or long, may only toggle its art mode.

## Switching on

A TV that is off hears nothing but Wake-on-LAN, and only when its network settings allow it to be switched on by a
mobile device. The plugin sends one magic packet to `wakeAddress`, UDP port 9, for the hardware address the TV told
when it was paired.

The packet is a broadcast, which does not leave the network it is sent in. For a backend in a container or cluster
network of its own, set `wakeAddress` to the broadcast address of the home network, such as `192.0.2.255`; that
works only where the routers on the way forward such packets. Nothing answers a Wake-on-LAN packet: the command
succeeds when the packet was sent, also when the TV stays off.

## Security

The connection on port 8002 is encrypted, but the TV shows a certificate that no authority vouches for, and the plugin
accepts any certificate, as Home Assistant does. Whoever can answer at the address of the TV or change the traffic on
the way can therefore read the token.

Before the plugin opens a connection or sends a command, it reads the device information at the address and compares
the hardware address, or else the identifier, with the paired TV. A device that tells another one, tells none, or does
not tell its device information gets neither the token nor a key, a volume or a mute; only keys and apps still use a
connection that is already open while the device information fails. That catches an address that moved to another
device, not somebody who pretends to be the TV. Keep the TV in a network you trust.

Pairing tries port 8002 first. When the TV says that it uses tokens, pairing uses only that port. Otherwise it falls
back to the unencrypted port 8001 when 8002 does not open, also when somebody on the way blocks 8002.

A TV on port 8001 has no encryption and no token. The device information and the UPnP volume service are plain
HTTP, as the TV serves them. The token gives control over the TV and nothing else.

## Troubleshooting

| What you see | What to do |
|---|---|
| Setup: "does not answer on port 8001" | Turn the TV on and check the address. A TV from before 2016 is not supported |
| Setup: "The TV refused Reeve" | On the TV, open Settings, General, External Device Manager, Device Connection Manager, and allow Reeve or set access notification to first time only |
| Setup: "Nobody accepted" | Accept the question on the screen of the TV with its remote control within two minutes |
| Setup: the step on the screen never ends | The Reeve backend restarted during the pairing. Go back and enter the address again |
| Setup: "pairs with a PIN" | The TV is an H or J model from 2014 or 2015, which this plugin does not support |
| The problem `PAIRING_REFUSED`, the TV is offline | The TV does not accept Reeve any more. Allow Reeve in the Device Connection Manager of the TV, then edit the instance to pair it again. The plugin does not notice by itself that Reeve is allowed again: it tries again only when the instance is edited or starts |
| The problem `NOT_LET_IN`, the instance is degraded | The TV is on and asks on its screen whether Reeve may control it, which means it forgot the token. Edit the instance to pair it again and accept on the screen. Until then the TV is asked again every five minutes and whenever a key is sent; power, volume and mute still work where the TV tells its `PowerState` |
| "Another TV answers", "does not tell which TV it is" | The address belongs to another device now. Edit the instance and enter the right one |
| "answers but does not tell its device information" | Something answers on port 8001 with an error. Restart the TV; if it stays, check the address. Nothing is sent and no state is reported meanwhile |
| "its remote control does not answer" | The TV is on, but port 8002 or 8001 does not open. Restart the TV and check that nothing blocks the port. Power, volume and mute are still reported |
| "The address of the TV is ambiguous" | Write an IPv4 address as four plain decimal numbers without leading zeros |
| The TV asks on its screen again after a restart | The TV gave a new token that could not be saved. Grant the `settings` permission |
| No volume or mute | The TV did not answer at `upnpLocation` while it was on. Set the URL of its description, or `none` to stop the attempts |
| Switching on does nothing | See [Switching on](#switching-on) |

## More

How the plugin works inside is in [Samsung Smart TV internals](../../docs/reference/samsungtv.md).
