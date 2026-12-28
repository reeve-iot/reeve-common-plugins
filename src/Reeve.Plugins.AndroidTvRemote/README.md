# Android TV and Google TV

Controls one Android TV or Google TV directly over the home network: power, volume, mute, apps and the keys of the
remote control, and reports whether the TV is on, its volume and which app is open. One instance of the plugin is one
TV, shown in Reeve as a media player.

It speaks version 2 of the "Android TV Remote" protocol, the one Google's own remote control app uses. The protocol
layer is written from public descriptions; see [Android TV and Google TV
internals](../../docs/reference/androidtv-remote.md).

## Requirements

- An Android TV or Google TV device whose system app **Android TV Remote Service** has version 5 or later (since
  September 2021). When the Google TV app on a phone can control the TV, this plugin should too.
- The Reeve backend reaches the TV on TCP ports 6466 (remote control) and 6467 (pairing).
- To switch the TV on from Reeve, its network standby is on, so that it stays reachable while it is off.
- A Reeve host with Reeve SDK 1.16.0 support.

## Installation

Install **Android TV and Google TV** from the plugin marketplace in Reeve, where the official index lists it, then add
an instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/androidtv-remote`.

The plugin registers an mDNS matcher for `_androidtvremote2._tcp.local`, so Reeve's own discovery offers the TVs it
finds and fills in the address.

## Configuration

Turn the TV on and enter its address. The TV shows a code of six characters. Enter it, and Reeve is paired.

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `host` | Text | yes | | The IP address or name of the TV. Give it a fixed one in the router |
| `currentApp` | Boolean | no | `true` | Reads which app is open. Reeve then counts as a keyboard of the TV. Switch it off when the TV asks you to use the keyboard on a mobile device |
| `apps` | Large text | no | | The apps to offer as sources, one on each line, see below |

Pairing fills in the rest: `deviceId`, `name`, `model`, `tvFingerprint`, and the secret `certificate`.

- **A mistyped code** can be corrected as long as the TV shows it. When the TV does not accept the code or has closed
  the pairing, it shows a new one, and the setup says so.
- **Enter the code within ten minutes.** The pairing is a connection held by the process that started it. When it
  expired, or that process was stopped, replaced or is another one now, the setup shows a new code on the TV instead
  of failing.
- **Editing the instance** keeps the pairing. Switch **Pair again** on to pair the same TV once more. When another TV
  answers at a new address, the setup pairs that one.

### Apps

The TV does not tell its apps, so name the ones you want to choose:

```text
YouTube = com.google.android.youtube.tv https://www.youtube.com
Netflix = com.netflix.ninja https://www.netflix.com/title
Radio = com.example.radio
News = https://news.example/live
```

Each line is a name and a package, a link, or a package followed by a link. With a link the plugin opens the link;
with only a package it asks the TV's Play Store to open the app, which many apps no longer allow. Use both where you
can: the link opens the app, and the package shows in Reeve that it is open. The property `androidtv.appId` tells the
package of the app that is open now.

## Permissions

| Permission | Why |
|---|---|
| `settings` (optional) | Saves the new pairing when you repair the problem `PAIRING_REFUSED`. Without it, edit the instance to pair again |

The plugin opens its own TCP sockets, which need no permission.

## The device

| Member of the media player | TV |
|---|---|
| `mediaplayer.isOn`, `mediaplayer.state` | `on` or `off`, as the TV tells it. The TV does not tell what plays |
| `mediaplayer.volume` | 0 to 100. The TV has no command for a volume, so the plugin presses volume up or down until the TV tells the wanted level. Offered once the TV tells its volume, which it does not when an external sound system has it |
| `mediaplayer.isMuted` | Offered together with the volume |
| `mediaplayer.source` | The app that is open, when the configuration names it by its package. Selecting one opens it |
| `mediaplayer.command` | `play`, `pause`, `stop`, `next`, `previous`, sent as keys |

The vendor property `androidtv.appId` is the package of the app that is open.

### When a command counts as done

| Command | Done when |
|---|---|
| Power, volume, mute | The TV reports the new state |
| Opening an app whose package is known | The TV reports that the app is open. With `currentApp` off it cannot, and the command counts as done when it was sent |
| Opening a link without a package, every key, playback commands | The command was sent. The protocol confirms none of these |

In standby, switch the TV on first, or in the same command: apps, volume and mute are refused until it is on.

A command the TV did not confirm in time, or during which the connection ended, fails as timed out and says that it may
have been carried out. One the TV answers with an error fails. A command that is refused before it is sent changes
nothing.

### Raw commands

Each is a writable vendor property of the TV: set it under the device's unmapped properties, or through the API, one
property per request. `sendKey` also works while the TV is off; `launch` is refused then, because it needs the TV on.

```http
POST /api/devices/{deviceId}/raw-properties
Content-Type: application/json

{"properties":{"sendKey":"home"}}
```

| Property | Value | What it does |
|---|---|---|
| `sendKey` | `"home"`, `{"key":"home","hold":true}`, or `{"keys":["1","2"]}` with up to 32 | Presses a key, holds it for a second, or presses several in a row |
| `launch` | `"com.netflix.ninja"` or `{"app":"com.netflix.ninja"}` | Opens an app of the configuration by name or package, any package, or a link |

The object forms need the API: the UI and the *Set Raw Device Property* workflow block send text, which is taken as the
key or the app itself.

The keys are `up`, `down`, `left`, `right`, `center`, `back`, `home`, `menu`, `settings`, `search`, `assist`, `enter`,
`delete`, `escape`, `power`, `sleep`, `wakeUp`, `volumeUp`, `volumeDown`, `mute`, `playPause`, `play`, `pause`,
`stop`, `next`, `previous`, `rewind`, `fastForward`, `record`, `audioTrack`, `captions`, `channelUp`, `channelDown`,
`lastChannel`, `guide`, `info`, `tv`, `dvr`, `bookmark`, `tvInput`, `hdmi1` to `hdmi4`, `red`, `green`, `yellow`,
`blue`, `0` to `9` and `f1` to `f12`. Which of them do something depends on the TV and the app that is open.

## Security

The pairing gives full control of the TV. Reeve proves itself with a certificate whose key the plugin makes for each
pairing; Reeve stores it encrypted, and the plugin never writes it to a log or a health message. The plugin remembers
the fingerprint of the TV's own certificate and sends nothing to a device that shows another one. To revoke Reeve's
access, clear the storage of **Android TV Remote Service** on the TV, which forgets every paired remote.

## Troubleshooting

| What you see | What to do |
|---|---|
| "does not answer on port 6466" | Normal while the TV is off and leaves the network. Otherwise check the address. Some TVs need a setting such as "Screenless service" or a network standby to stay reachable |
| The TV does not switch on | Turn on the network standby in the settings of the TV |
| The problem `PAIRING_REFUSED` | The TV forgot Reeve. Run the repair and enter the code the TV shows. The plugin keeps trying every few minutes, and connects at once after the repair |
| "is not the TV this instance is paired with" | Another device has the address now, or the TV was reset. Give the TV its address back in the router, or edit the instance and pair it |
| "ends the connection before it tells its state" | Restart the TV. When it stays so, edit the instance and switch Pair again on |
| "does not offer keys", "does not offer to open apps" | On the TV, clear the storage of the system app Android TV Remote Service, then pair again |
| The TV asks to use the keyboard on a mobile device | Switch `currentApp` off |
| No volume | An external sound system has the volume. The keys `volumeUp`, `volumeDown` and `mute` may still work |
| "did not report that the app is open" | The app may not allow being opened by its package. Add a link to its line |
| The device goes offline and back every few seconds | Restart the TV after pairing |

After a connection ends the plugin tries again after 2 seconds, and after failures less often, up to every minute. A
resync tries at once.

## More

How the plugin works inside is in [Android TV and Google TV internals](../../docs/reference/androidtv-remote.md).
