# Apple TV

Controls one Apple TV directly over the home network: power, apps, playback, volume and the keys of the remote, and
reports what is playing. One instance of the plugin is one Apple TV, shown in Reeve as a media player.

It ports the behaviour of the Home Assistant integration `apple_tv` (Apache-2.0). The protocols come from the
unmodified package [AppleTvControlLibrary](https://github.com/oznetmaster/AppleTvControlLibrary) (MIT), a C# port of
[pyatv](https://github.com/postlund/pyatv) (MIT).

## Requirements

- An Apple TV HD or Apple TV 4K with tvOS 15 or later. The Apple TV 3 and older, HomePod and AirPort Express are not
  supported, and neither is streaming media to the Apple TV.
- The Reeve backend reaches the Apple TV over IPv4: UDP port 5353, the Companion port it tells there, TCP port 7000, and
  two more TCP ports that the Apple TV opens for each AirPlay session.
- A Reeve host with Reeve SDK 1.16.0 support.

The plugin is checked against a simulated Apple TV, not against a real one.

## Installation

Install **Apple TV** from the plugin marketplace in Reeve, where the official index lists it, then add an instance
under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/apple-tv`.

## Configuration

Wake the Apple TV and enter its address. It shows a PIN on its screen, which pairs its remote control (Companion). With
**Now playing** on, it then shows a second PIN, which pairs AirPlay.

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `host` | Text | yes | | The IPv4 address or name of the Apple TV. Give it a fixed one in the router. Loopback, multicast, broadcast and unspecified addresses are refused |
| `nowPlaying` | Boolean | no | `true` | Pairs AirPlay as well. Without it Reeve does not see what is playing |
| `companionPort` | Integer | no | | Empty: the plugin asks the Apple TV over mDNS on every connection, because the port can change. Set it only when UDP port 5353 of the Apple TV cannot be reached |
| `airPlayPort` | Integer | no | `7000` | |

Pairing fills in the rest: `deviceId`, `name`, and the secrets `companionCredentials` and `airPlayCredentials`.

A PIN that starts with 0 does not work with the library. The setup says so, and the Apple TV shows a new one.

Enter the PIN within ten minutes; after that the plugin closes the pairing and the setup starts again.

The first PIN finishes the pairing of the remote control on the Apple TV at once. When you close the setup after it, or
AirPlay then fails, an entry named Reeve stays on the Apple TV although Reeve did not keep the pairing, and every
further pairing adds another. Remove it on the Apple TV under Settings, Remotes and Devices.

Editing the instance pairs the Apple TV again. Do that when it does not accept Reeve any more, or to add or drop Now
playing.

## Permissions

None. The plugin opens its own TCP and UDP sockets, which need no permission.

## The device

| Member of the media player | Apple TV |
|---|---|
| `mediaplayer.isOn` | Off sends Sleep, on sends Wake. An Apple TV that sleeps reads as off |
| `mediaplayer.state` | `off`, `idle`, `playing`, `paused`, `buffering`; without Now playing only `on` and `off` |
| `mediaplayer.command` | `play`, `pause`, `stop`, `next`, `previous`; without Now playing no `stop` |
| `mediaplayer.source` | The installed apps by name, read when the plugin connects and on a resync. Selecting one opens it; it reads as the app that plays, not the one on the screen |
| `mediaplayer.volume` | 0 to 100. Offered once the Apple TV can set a volume itself, which it cannot over HDMI-CEC or infrared |
| `mediaplayer.mediaTitle`, `mediaplayer.mediaArtist` | With Now playing |
| `mediaplayer.position`, `mediaplayer.duration` | With Now playing, in seconds. Writing the position seeks |

These read-only properties have no member in Reeve's media player and appear as vendor properties while the Apple TV
tells them: `appletv.app`, `appletv.appId`, `appletv.album`, `appletv.series`, `appletv.season`, `appletv.episode`,
`appletv.shuffle`, `appletv.repeat` (`off`, `track`, `all`) and `appletv.keyboardFocused`.

### Raw commands

Each is a writable vendor property of the Apple TV: set it under the device's unmapped properties, or through the API,
one property per request:

```http
POST /api/devices/{deviceId}/raw-properties
Content-Type: application/json

{"properties":{"sendKey":"home"}}
```

| Property | Value | What it does |
|---|---|---|
| `sendKey` | `"menu"`, or `{"key":"menu","hold":true}` | Presses a key, or holds it for a second: `up`, `down`, `left`, `right`, `select`, `menu`, `home`, `playPause`, `volumeUp`, `volumeDown`, `channelUp`, `channelDown`, `guide`, `screensaver`, `controlCenter` |
| `skip` | `"forward"` or `"backward"` | Skips by the interval the app prefers, or 15 seconds; without Now playing 10 seconds |
| `launch` | `"com.apple.TVMusic"` | Opens an app by its bundle identifier, or a URL that an installed app handles |
| `setText`, `appendText` | `"…"` | Replaces or extends the text of the focused text field; `""` with `setText` clears it |
| `setShuffle` | `"on"` or `"off"`; the API also takes the JSON values `true` and `false` | Needs Now playing |
| `setRepeat` | `"off"`, `"track"` or `"all"` | Needs Now playing |

A value may also be written as an object with the field `key`, `direction`, `app`, `text`, `shuffle` or `repeat`, for
example `{"properties":{"skip":{"direction":"forward"}}}`. The object forms need the API: the UI and the
*Set Raw Device Property* workflow block send text, which is taken as the value itself.

Reeve keeps every request in the device's command history, so the text sent with `setText` or `appendText` is stored
there. Do not send passwords this way.

Artwork has no place in Reeve's media player and is left out.

## Security

Both pairings give full control of the Apple TV. Reeve stores them encrypted, and the plugin never writes them to a
log or a health message. Every connection is encrypted and starts with both sides proving their identity, so another
device that takes the address of the Apple TV gets nothing. To revoke Reeve's access, remove it on the Apple TV under
Settings, Remotes and Devices, and under AirPlay and HomeKit.

## Troubleshooting

| What you see | What to do |
|---|---|
| "answers mDNS queries on UDP port 5353" | Check the address and wake the Apple TV. When it is in another network, let UDP port 5353 through or set `companionPort` |
| Setup: "refuses to start the pairing" | After several wrong PINs the Apple TV refuses for a while. Wait a few minutes |
| Setup: "accepts connections … but does not answer the pairing" | Check the address and `companionPort`, and wake or restart the Apple TV |
| Setup: "does not start the AirPlay pairing" | Switch AirPlay on in the settings of the Apple TV, or finish without Now playing |
| "is not the Apple TV this instance is paired with" | Another device has the address now, or the Apple TV was reset. Give the Apple TV its address back in the router, or edit the instance, enter the new address and pair again |
| The problem `PAIRING_REFUSED` | Reeve was removed on the Apple TV. Edit the instance to pair again. The plugin keeps trying, at most every few minutes |
| The device is offline | The health message says why. The plugin tries again after 15 seconds and then less often, up to every five minutes; a resync tries at once |
| No volume | The Apple TV leaves the volume to the TV or receiver. The keys `volumeUp` and `volumeDown` may still work |
| "nothing that plays takes it now" | The app that plays does not take this command |
| "refused the command" with a name such as `SkipAdProhibited` | The reason the Apple TV gave |
| "It may have been carried out" | The Apple TV did not confirm the command, or a stop or a cancelled call cut it off. Look at the Apple TV before you repeat it |
| A new app is missing in the sources | Resync the device |

## More

How the plugin works inside is in [Apple TV internals](../../docs/reference/apple-tv.md).
