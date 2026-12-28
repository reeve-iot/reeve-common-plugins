# Changelog

All notable changes to this project are documented in this file. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

A release of every plugin has a section `## X.Y.Z - YYYY-MM-DD`; a release of one plugin has a section
`## <pluginTypeId> X.Y.Z - YYYY-MM-DD`.

## Unreleased

### Changed

- Every plugin is built against Reeve SDK 1.17.2 and declares `minSdkVersion` 1.17.2, so update Reeve first.

## ha-mqtt-discovery 1.8.1 - 2026-12-28

Built on Reeve SDK 1.17.2. It needs a Reeve host with SDK 1.17.2 support, so update Reeve first.

### Fixed

- Devices are offline while the MQTT broker cannot be reached and return with it. Before, they stayed online although
  every command failed.
- A device that its availability topic reports offline no longer turns online when the broker replays its last state or
  the device is discovered again.

## zigbee2mqtt 1.8.1 - 2026-12-28

Built on Reeve SDK 1.17.2. It needs a Reeve host with SDK 1.17.2 support, so update Reeve first.

### Fixed

- Devices are offline while the MQTT broker cannot be reached and return with it. Before, they stayed online although
  every command failed.
- Devices are offline while Zigbee2MQTT itself is stopped and return with it. Before, they stayed online, and a command
  went to the broker with nobody to carry it out.
- A device that its availability topic reports offline no longer turns online when the broker replays its last state or
  the device is discovered again.

## homekit-controller 1.8.1 - 2026-12-28

Built on Reeve SDK 1.17.2. It needs a Reeve host with SDK 1.17.2 support, so update Reeve first.

### Changed

- Deleting a running instance also removes the pairing from the accessory, so that it can be paired again without a
  reset. The delete dialog says so.

## lg-thinq 1.1.1 - 2026-12-28

Built on Reeve SDK 1.17.2. It needs a Reeve host with SDK 1.17.2 support, so update Reeve first.

### Changed

- Deleting a running instance also deregisters its client at LG.

## apple-tv 1.7.3 - 2026-12-28

Built on Reeve SDK 1.17.2. It needs a Reeve host with SDK 1.17.2 support, so update Reeve first.

### Fixed

- A command that is still waiting when the plugin stops is no longer sent.

## rtsp-camera 1.7.2 - 2026-12-28

Built on Reeve SDK 1.17.2. It needs a Reeve host with SDK 1.17.2 support, so update Reeve first.

### Changed

- An ONVIF answer that is larger than 2 MiB, brings a document type or is nested deeper than 64 levels is refused, so a
  faulty device cannot keep the backend busy. A redirect to another host is refused, and a camera clock that is more
  than 150 years off is ignored.

## onvif 1.0.0 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Added

- ONVIF Camera (`onvif`): a new plugin that adds an ONVIF camera from its address and sign-in. It finds the stream
  itself and reports motion, person, vehicle, animal, face and package detections, doorbell rings, line crossings,
  tampering and digital inputs, and controls pan, tilt, zoom, presets and relay outputs. Cameras on the local network
  are offered under discovered devices once one instance exists. The camera is called over HTTP, with a digest in place
  of the password.

## ha-mqtt-discovery 1.8.0 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Changed

- The plugin speaks MQTT 3.1.1 unless `UseMqtt5` is on, as documented. Until now it spoke MQTT 5 in every case, so a
  broker that accepts only version 3 refused it. An existing installation needs no change, unless its broker accepts
  only version 5: turn `UseMqtt5` on there. The health says so in that case.

### Fixed

- A component or device that is removed while its retained configs are being processed no longer comes back, and one
  that is added or announced again at that moment no longer goes missing.
- A device that is removed shortly after Reeve connected to the broker, while its configs still settle, no longer stays
  in Reeve.
- A device that moves from single config topics to a device-based config, or back, is no longer removed from Reeve when
  its old topics are emptied, and `{"migrate_discovery": true}` no longer adds a device named after the topic, such as
  `switch_relay_1`. A device of that kind that an earlier version added stays in Reeve; delete it there.
- Switches of one device whose config topics differ only in the node id are all shown when each has its own `unique_id`.
  Only one of them was. The channels shown before keep their numbers. A forgotten old topic can now show up as a channel
  of its own; empty it on the broker.
- A removal that Reeve fails to take is reported again, and a device whose configs keep arriving no longer holds up the
  other devices.
- Stopping an instance or losing the ingest lease while retained configs settle always closes the broker connection. The
  stop could fail and leave the connection open.
- A supported template is no longer refused as unsupported on a busy host, which left the component without the value or
  command it covers.
- An instance whose MQTT broker refuses the login says so in its health.
- An instance whose subscriptions the MQTT broker refuses is Degraded and says so, instead of Healthy.
- With `UseMqtt5` on, a command the MQTT broker does not allow fails instead of being reported as sent.
- A command that is being sent while its instance is removed or restarted no longer fails after it went out, and one
  queued behind it no longer hangs. A stop that overlaps the removal of the instance no longer fails.

## zigbee2mqtt 1.8.0 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Changed

- The plugin speaks MQTT 3.1.1 unless `UseMqtt5` is on, as documented. Until now it spoke MQTT 5 in every case, so a
  broker that accepts only version 3 refused it. An existing installation needs no change, unless its broker accepts
  only version 5: turn `UseMqtt5` on there. The health says so in that case.

### Fixed

- An instance whose MQTT broker refuses the login says so in its health.
- An instance whose subscriptions the MQTT broker refuses is Degraded and says so, instead of Healthy.
- With `UseMqtt5` on, a command the MQTT broker does not allow fails instead of being reported as sent.
- A command that is being sent while its instance is removed or restarted no longer fails after it went out, and one
  queued behind it no longer hangs. A stop that overlaps the removal of the instance no longer fails.

## frigate-events 1.8.0 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Changed

- The plugin speaks MQTT 3.1.1 unless the new setting `UseMqtt5` is on. Until now it spoke MQTT 5 in every case, so a
  broker that accepts only version 3 refused it. An existing installation needs no change, unless its broker accepts
  only version 5: turn `UseMqtt5` on there. The health says so in that case.

### Fixed

- An instance whose MQTT broker refuses the login says so in its health.
- An instance whose subscriptions the MQTT broker refuses is Degraded and says so, instead of Healthy.
- An instance whose MQTT broker cannot be reached is Degraded instead of Healthy or connected.

## androidtv-remote 1.0.1 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- `sendKey` and `launch` can now be set from the UI, a workflow or the API. `sendKey` also works while the TV is off;
  `launch` needs the TV on. Through the API the value is given under the property name, such as `{"sendKey":"home"}`.

## home-connect 1.0.1 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- `startProgram`, `selectProgram`, `setOption`, `setSetting` and `runCommand` can now be set from the UI, a workflow or
  the API, so a programme can be started with its temperature or duration. The value is given under the property name,
  such as `{"runCommand":"BSH.Common.Command.OpenDoor"}`.

## dlna 1.7.2 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- A command the renderer refuses now says why, with the UPnP error the renderer gives, or the HTTP status.

## home-connect 1.0.0 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Added

- Home Connect (`home-connect`): a new plugin for Bosch, Siemens, Neff, Gaggenau and other appliances of a Home Connect
  account, through the official cloud API and with an application you register yourself. It shows programmes, state,
  remaining time, doors, temperatures and lights, chooses, starts, pauses and stops programmes, and sets temperatures of
  cooling compartments. The sign-in uses a code, so Reeve needs no public address.

## androidtv-remote 1.0.0 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Added

- Android TV and Google TV (`androidtv-remote`): a new plugin that controls an Android TV or Google TV over the home
  network with the protocol of Google's remote control app. It pairs with the code on the screen and shows the TV as a
  media player with power, volume, mute and the apps you name. Raw commands press the keys of the remote control and
  open any app or link.

## lg-thinq 1.0.0 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Added

- LG ThinQ (`lg-thinq`): a new plugin for the LG appliances of a ThinQ account, through LG's official ThinQ Connect
  cloud API with a personal access token and LG's API key. It watches and controls air conditioners, air purifiers,
  dehumidifiers, hoods, refrigerators, washers and dryers, and shows kimchi refrigerators. Changes arrive over LG's push
  connection, and notifications such as the end of a wash become device events. The energy usage of appliances with a
  meter is read once a day.

## denonavr 1.7.2 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- A sound mode sent together with a new power or source value is confirmed only when the receiver reports the mode or
  its family for a second together with the new values. The other values of the command no longer wait for the sound
  mode.
- The address of a discovered receiver is filled in when it is added.
- A power, source, volume or mute command that the receiver ignores now fails after 3 seconds, 10 after a power-on,
  and one that ends in another value fails and names it. A command to a zone in standby is not sent, unless it
  switches the zone on.

## sonos 1.7.2 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- A replica that lost a speaker no longer reports it online or offline over its new holder.

## cast 1.7.1 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- Another device that answers at the address of a known one is not shown or controlled as that one. A device listed in
  `StaticDevices` is whatever answers at the listed address.
- A replica that lost a device no longer reports it online or offline over its new holder.

## dlna 1.7.1 - 2026-12-28

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- A static renderer that is off when the instance starts connects once it answers, without a restart.
- A renderer that has not answered for 24 hours is dropped, so a retired one no longer keeps the instance Degraded.
- A renderer that cannot be reached from the first poll is reported offline, and a replica that lost a renderer no
  longer reports it online or offline over its new holder.
- A device that took over the address of an offline renderer no longer appears under the old name and no longer gets
  its commands.
- A volume range that could not be read when the renderer connected is read again by the next poll.
- Static renderers that move to another listed address connect there with the next scan.
- A lease that cannot be released no longer stops the remaining renderers from being released or a renderer from
  reconnecting.

### Security

- XML nested deeper than 64 levels is refused, so a device on the network cannot keep the CPU busy with it.

## sonos 1.7.1 - 2026-12-27

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- A seek, `next` or `previous` that the speaker refuses fails with the reason instead of being reported as done.
- A refused `play`, `pause` or `stop` counts as done only when the speaker is already in that state.
- A refusal after earlier steps of a command says how far the command got.

## denonavr 1.7.1 - 2026-12-27

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- A sound mode that the receiver ignores fails and names the mode instead of being reported as set. Some modes cannot be
  checked; the README lists them.

## unifi-protect 1.7.1 - 2026-12-27

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- A console certificate that does not match the pinned SHA-256, or is not trusted, is named in plain words.
- A lost connection to the console is named instead of showing an internal error text.

## samsungtv 1.7.1 - 2026-12-27

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- The raw command `sendKey` can be sent: it is a writable vendor property, such as
  `{"properties":{"sendKey":"KEY_HOME"}}`.

## apple-tv 1.7.1 - 2026-12-27

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- The raw commands can be sent: they are writable vendor properties, such as `{"properties":{"sendKey":"home"}}`.
  `setShuffle` takes `on` and `off`.

## homekit-controller 1.7.1 - 2026-12-27

Built on Reeve SDK 1.16.0. It needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Fixed

- HomeKit Device: an alarm panel can be armed and disarmed. Every such command was refused as a capability the alarm
  does not support.

## 1.7.0 - 2026-12-27

Built on Reeve SDK 1.16.0. Every plugin needs a Reeve host with SDK 1.16.0 support, so update Reeve first.

### Added

- Apple TV (`apple-tv`): a new plugin that controls an Apple TV HD or 4K with tvOS 15 or later over the home network.
  It pairs with the PINs on the screen and shows the Apple TV as a media player with power, apps, playback, volume and
  what is playing; raw commands press the keys of the remote and enter text.
- Denon and Marantz AV receivers (`denonavr`), a port of Home Assistant's `denonavr` integration: one instance per
  receiver, with power, volume, mute and source for the main zone, zone 2 and zone 3, and the sound mode, what is
  playing and the transport buttons in the main zone. State is polled over HTTP and, with pushed updates on, read at
  once when the receiver reports a change over telnet.
- Bambu Lab: a new plugin for Bambu Lab 3D printers on the local network. It reports the print (state, stage, remaining
  time, progress, layers), the nozzle, bed and chamber temperatures, the fans, the chamber light, the humidity and
  temperature of each filament system and its trays, and offers the camera of a printer with an RTSP stream to the media
  plane. It pauses, resumes and stops a print and sets the speed, the nozzle and bed temperatures, the fans and the light
  on a printer in LAN Only Mode with Developer Mode on.
- Broadlink (`broadlink`): a new plugin for Broadlink devices on the local network. It switches the SP, MP and BG
  plugs and power strips and reports their meters, reads the A1 and A2 sensors, and sends and learns infrared and
  radio codes with the RM universal remotes.
- Meross: a new plugin that controls a Meross plug, switch, bulb, light strip, garage door opener, roller shutter,
  thermostat or hub with its valves and sensors over the device's local HTTP interface, without the Meross cloud.
- Samsung Smart TV (`samsungtv`): a new plugin that controls a Samsung TV with Tizen from 2016 or later over the
  home network. It pairs on the screen of the TV and shows it as a media player with power, volume, mute, apps and
  playback keys; the raw command `sendKey` presses any key of the remote control.
- Sonos (`sonos`): a new plugin that finds Sonos speakers over SSDP or from one static address and exposes each room as a
  media player with playback, volume, mute, seek, the line-in and TV inputs and the Sonos favourites as sources. Group,
  shuffle, repeat, album and battery are read-only vendor properties.
- Reolink (`reolink`): a new plugin for Reolink cameras, doorbells and recorders over their local HTTP API. Every
  connected channel becomes a Camera device whose picture the media plane pulls over RTSP, with motion, person,
  vehicle, animal, face and package detections, doorbell presses, night vision, infrared lights, floodlight, status
  light, zoom and presets. A camera with a siren also gets a Siren device.
- UniFi Protect: a new plugin, `unifi-protect`, that brings the cameras, doorbells, floodlights and sensors of a UniFi
  Protect console into Reeve through the console's integration API and an API key, with motion, smart
  detections and doorbell rings. Live video and snapshots need a console certificate that Reeve trusts; the default
  self-signed one gives no picture.
- HomeKit Device (`homekit-controller`): a new plugin that pairs with a HomeKit accessory or bridge over the local
  network and controls it directly, without an Apple home hub. Lights, outlets, switches, thermostats, sensors, smoke
  and carbon monoxide detectors, locks, window coverings, garage doors, fans, valves and security systems become
  Reeve devices. Bluetooth LE and Thread accessories are not supported.

### Changed

- Every plugin is built against Reeve SDK 1.16.0 and declares `minSdkVersion` 1.16.0.

### Fixed

- ESPHome: the notices file names the work of others inside `BouncyCastle.Cryptography`, such as JZlib and the bzip2
  code of Apache Ant, with its licence texts.

## 1.6.0 - 2026-12-23

Built on Reeve SDK 1.14.1. Every plugin needs a Reeve host with SDK 1.14.1 support, so update Reeve first.

### Added

- Frigate events: with `SoundDetection` on, the plugin reports `camera.listening` every 5 seconds while Frigate
  receives audio from the camera, with the sounds going on at that moment. The baby monitor needs these reports; without
  them it shows that nobody hears the camera. Set Frigate's `audio.max_not_heard` to 3 to 5 for a baby monitor.

### Changed

- Every plugin is built against Reeve SDK 1.14.1 and declares `minSdkVersion` 1.14.1.
- Notifications and ntfy: on a host with SDK 1.13.0 a workflow notification that a channel did not take is retried for
  up to 24 hours, as an alert is, and no longer fails the workflow block.

## ha-mqtt-discovery 1.5.1 - 2026-12-23

Built on Reeve SDK 1.13.0. It needs a Reeve host with SDK 1.13.0 support, so update Reeve first.

### Added

- Valves, humidifiers, water heaters, vacuums and alarm panels (read-only) are added with their own device types.
  `number`, `select` and readings without a capability are shown as properties. A device that was added as unknown
  changes its type, so check the dashboards and automations that use it.
- The README describes how to bridge Home Assistant's own entities to Reeve.

### Fixed

- Commands to JSON lights carry `state`, so brightness, colour and effect take effect.
- Light effects and fan presets can be set.
- A fan's speed is reported, and is shown and set in percent whatever its speed range.
- A lock whose command template contains `{{ code }}` can be controlled.
- Every availability topic is followed, and `availability_mode` is respected.
- A thermostat's `heat_cool` mode and its low and high setpoints are read.
- A cover that reports no position no longer shows 0 %.

## midea-ac 1.5.1 - 2026-12-17

Built on Reeve SDK 1.9.0.

### Fixed

- Midea AC: when the plugin started while the unit was unreachable on UDP 6445 and no `DeviceId` was configured, the
  failed discovery was remembered for an hour and the unit stayed offline until the instance was reloaded. Every
  reconnect attempt now probes again, so the unit is found within about two minutes of answering. The limit of one
  credential fetch per hour is unchanged.

## csharp-script 1.0.0 - 2026-12-16

Built on Reeve SDK 1.9.0. It needs Reeve 1.5.0, the first release that serves the script host to a pooled block and no
longer ships the block built in.

### Added

- C# Script (`csharp-script`): a new plugin that provides the `CSharpScript` workflow block, which Reeve no longer
  ships built in. It keeps the block's id, configuration and dynamic ports, so existing workflows run once it is
  installed. Scripts run in the plugin's pool with the script host acting as the workflow's owner; the plugin
  requests `workflows.script-host` and, optionally, `http.outbound` to any host. A failure carries the code
  `csharp-script-compilation-failed`, `csharp-script-runtime-error` or `csharp-script-host-not-granted` and arrives in
  a Catch branch as the pool's coded failure, where the built-in block's failures had the code `block-failed` and the
  exception type `CSharpScriptCompilationException` or `CSharpScriptExecutionException`: a Catch branch or error
  policy that matched those must match the new codes. A `TaskCanceledException` a script raises itself, such as an
  HTTP timeout, still fails the node with `block-failed` and is retried under the node's retry policy.

## 1.5.0 - 2026-12-15

Built on Reeve SDK 1.9.0. Every plugin needs a Reeve host with SDK 1.9.0 support.

### Changed

- Every plugin is built against Reeve SDK 1.9.0 and declares `minSdkVersion` 1.9.0, so it needs a Reeve host with SDK
  1.9.0 support. `ReeveWorkflow.Abstractions` moves to 1.3.1, the lowest version the SDK 1.9.0 packages accept.
- Cast, DLNA, ESPHome and Frigate events: a failure in a background task that was swallowed silently, such as the
  ownership fence loop, the connection teardown or the motion heartbeat, is now logged.
- Internal clean-up with no change in behaviour in Discord webhook, HA MQTT discovery, Midea AC, Notifications and UniFi.
- Cast and Midea AC: methods above a cognitive complexity of 15 are split into smaller ones, with no change in behaviour.
- Zigbee2MQTT, Discord webhook, ntfy, NUT, Frigate events, DLNA and RTSP camera: methods above a cognitive complexity of 15 are
  split into smaller ones, with no change in behaviour.
- UniFi, Notifications and the shared MQTT broker client: methods above a cognitive complexity of 15 are split into smaller ones, with no change in behaviour.
- ESPHome and HA MQTT discovery: methods above a cognitive complexity of 15 are split into smaller ones, with no change in behaviour.
- Zigbee2MQTT: the plugin is split into parts for the broker link, the ingest lease, the device list, topic routing,
  state reporting and device classification, with no change in behaviour.
- HA MQTT discovery: the plugin is split into parts for the settings, the broker link, the ingest lease, the retained
  config buffer, component and device config intake, topic routing, state reporting, command publishing and the
  channel-number store, and reading a component config is split by concern, with no change in behaviour.

### Fixed

- HA MQTT discovery: a device is published only once its channel numbers are saved. A retained device whose flush
  took a late config or was interrupted and retried, a device whose save was cancelled, and a device updated by a
  component removal while it waited for a save could be published while its numbers were still unsaved.
- HA MQTT discovery: a device that waits for its channel numbers stops counting toward Degraded health once any later
  save stores them; it used to stay counted when its waiting config was removed.
- HA MQTT discovery: a raw command that is valid JSON but not one object, such as an array, or that names a key more
  than once, regardless of case, is refused as a bad `payloadJson` argument whose message says what is wrong, where it
  used to fail with a bare `InvalidOperationException`, a duplicate-key error or two publications to the same route.
  A follower replica refuses it the same way before forwarding.
- HA MQTT discovery: a device whose channels another writer of the channel map renumbered, for example through a late
  save by the previous lease holder, is refused: it is no longer ingested, its commands fail, and health is Degraded
  until the instance restarts or the lease moves. It used to be published and commanded with its old channel numbers
  while the saved map held the new ones.

## 1.4.0 - 2026-12-08

Built on Reeve SDK 1.4.0 and signed with the new ML-DSA-65 publisher key. Every plugin needs a Reeve host with
SDK 1.4.0 support.

### Added

- Cast: devices are authenticated with the Cast device-auth challenge, against Google's Cast root certificates,
  before any command is sent. A receiver that fails is rejected unless the new `AllowUnverifiedDevices` option,
  off by default, is turned on.

### Changed

- Every plugin declares `minSdkVersion` 1.4.0 in place of `minBackendVersion`, is built against the Reeve SDK 1.4.0
  packages and is packed with `Reeve.PluginDev` 1.4.0.
- The release workflow signs on `ubuntu-26.04`, checks the key against the ML-DSA-65 publisher key and requires
  every packed build to carry the committed `minSdkVersion`.
- ESPHome: a Bluetooth proxy is subscribed to raw BLE advertisements only. A proxy on ESPHome older than 2023.6
  cannot send them; it is no longer subscribed and logs a warning instead.
- Cast and ESPHome: work done for a received message, such as reporting state or discovery, stops with the
  connection that received it.

## 1.3.0 - 2026-12-06

### Changed

- Every plugin is packed with `Reeve.PluginDev` 1.3.0, so its packed `reeve-plugin.json` carries the `declared`
  section (the factory, the workflow blocks and the alert subscribers as the code answers them) that the Reeve 1.3.0
  platform requires to register a native plugin. The source manifests are unchanged, and the SDK packages and
  `minBackendVersion` stay at 1.1.0.
- The release workflow refuses a packed manifest without `declared.schemaVersion` 1.

## zigbee2mqtt 1.2.0 - 2026-12-01

### Changed

- `zigbee2mqtt` connects to the broker with its own MQTTnet client instead of the client the backend vended under
  `mqtt.outbound`. It no longer requests `mqtt.outbound` or a broker host, so an install or update asks for
  neither. The client keeps what the backend's did: a client id per replica, instance and role, reconnects with
  back-off, resubscription, the birth after resubscription, and an answer to a late will on the status topic. The
  broker connection is now the plugin's own socket, which the backend's host list and address check do not cover.
  A loopback `Host` is accepted and connected to.

## ha-mqtt-discovery 1.2.0 - 2026-12-01

### Changed

- `ha-mqtt-discovery` connects to the broker with its own MQTTnet client instead of the client the backend vended under
  `mqtt.outbound`. It no longer requests `mqtt.outbound` or a broker host, so an install or update asks for
  neither. The client keeps what the backend's did: a client id per replica, instance and role, reconnects with
  back-off, resubscription, the birth after resubscription, and an answer to a late will on the status topic. The
  broker connection is now the plugin's own socket, which the backend's host list and address check do not cover.
  A loopback `Host` is accepted and connected to.

## frigate-events 1.2.0 - 2026-12-01

### Changed

- `frigate-events` connects to the broker with its own MQTTnet client instead of the client the backend vended under
  `mqtt.outbound`. It no longer requests `mqtt.outbound` or a broker host, so an install or update asks for
  neither. The client keeps what the backend's did: a client id per replica, instance and role, reconnects with
  back-off, resubscription, the birth after resubscription, and an answer to a late will on the status topic. The
  broker connection is now the plugin's own socket, which the backend's host list and address check do not cover.

## 1.1.0 - 2026-12-01

### Changed

- Every plugin is built against the Reeve 1.1.0 SDK packages (`Reeve.PluginAbstractions`, `Reeve.PluginAuthoring`,
  `Reeve.Contracts`, `Reeve.Ble.Decoding`) and `ReeveWorkflow.Abstractions` 1.2.0, so its builds declare
  `minBackendVersion` 1.1.0 and require Reeve 1.1.0 or later.
- Releases are packed with `Reeve.PluginDev` 1.1.0, whose signature covers every file of a build
  (`reeve-build-v1:`), not only the entry assembly.

### Security

- `ha-mqtt-discovery`: the new `AllowedCommandTopics` setting limits the topics a discovery config can make the
  plugin publish commands to (`command_topic`, `set_position_topic` and every `…_command_topic` it reads). It takes
  patterns separated by commas or line breaks: `*` matches any characters, `/` included; `+` one whole level; `#`
  the last level, its parent and everything below. A command topic that matches no pattern is not used: the device
  is still added, read-only for that feature, with a warning and an entry in the plugin's diagnostics. Whatever
  the setting, a command topic is never used when it starts with `$`, holds `+`, `#`, a control character, a
  Unicode line separator or a format character (Cf, such as bidirectional controls and zero-width joiners), or is
  a discovery config topic or `<DiscoveryPrefix>/status`, so a config can no longer make Reeve forge discovery
  configs, Home Assistant's status or broker topics. The default `*` keeps existing installs working; tighten it
  to the topics your producers use, for example `zigbee2mqtt/+/set, zigbee2mqtt/+/set/+, kitchen-node/#`, then run
  Resync and check the warnings for refused topics. A lone `,` refuses every command topic. A malformed pattern
  makes the instance NotConfigured. A component re-published without a command topic it had, or removed from its
  device, no longer leaves that topic's command route behind. Log text a device supplies now also has Unicode line
  separators and format characters replaced.
- `ha-mqtt-discovery`: a publisher on the broker can no longer exhaust the host's memory or CPU. Discovery payloads
  are capped in size, a device config at 512 components, and the instance at 8192 components, 4096 device configs,
  16384 subscribed topics and 8192 buffered retained configs. Templates over 4096 characters are refused. The value
  template pattern no longer backtracks exponentially, and every pattern has a match timeout. State and availability
  topics with wildcards, a leading `$`, or another component's config topic are refused. A component without
  `unique_id` no longer replaces another one, and a moved `unique_id` drops the old topics. A `DiscoveryPrefix` with
  `+`, `#` or a leading `$` is refused.
- `zigbee2mqtt`: expose classification is linear instead of quadratic. Exposes are capped at 1024 per device,
  snapshots at 4096 devices and known devices at 4096. One malformed `bridge/devices` entry, including a coordinator
  with `"definition": null`, is skipped instead of dropping the whole snapshot. A `/set` topic with `+`, `#`, NUL or
  an empty level is refused instead of silently stripped.
- `frigate-events`: `CameraEventFeedConfiguration.ToString()` no longer prints the broker password. Over-long event
  strings are dropped, at most 32 zones are read, and the audio dedupe evicts the oldest sound when full.
- `esphome`: a node can no longer grow the plugin's memory without limit. Entity listings are accepted only while a
  listing runs, at most 1024 entities per node, states only for listed entities, and at most 512 BLE devices per
  proxy. mDNS results are capped at 256 discovered nodes, with stale never-connected nodes freed. A `mac` TXT
  value must be a MAC address, and object ids must use ESPHome's characters. A node whose connection is up is no
  longer moved to an address that another mDNS answer claims. Node and entity names are escaped in the plugin's
  views.
- `dlna`: renderer XML is parsed without DTD processing and capped at 1 MiB, so entity expansion is refused. An SSDP
  `LOCATION` must point at the responder, with at most 4 per responder and 64 per scan. Control and SCPD URLs and
  any redirect must stay on the description's host. Requests time out after 10 s.
- `cast`: at most 64 apps are kept from a receiver's status, and TCP connect plus the TLS handshake time out
  after 10 s.
- `unifi`: responses are buffered to at most 8 MiB, pages are read only up to the requested size, a scan stops at
  10,000 clients, and malformed controller JSON no longer throws out of discovery.
- `notifications`: with SMTP security `Auto` (the default), the SMTP password is sent only once the connection is
  encrypted. A server that offers no STARTTLS now fails the send instead of receiving the password in cleartext;
  choose `None` explicitly to keep a plaintext server. Webhook requests are disposed and time out after 30 s.
- `discord-webhook`: every post carries `allowed_mentions` with nothing allowed, so device-controlled text cannot
  ping `@everyone`, `@here` or roles; the `Discord.SendMessage` block can opt in with its new `AllowMentions` input.
  The stored webhook URL is checked again before every post, and health reports a URL that fails the check.
- `rtsp-camera`: `CameraConfiguration.ToString()` no longer prints the password or the stream URL.
- `midea-ac`: UDP discovery accepts replies only from the configured device address; a reply whose command id does
  not match the request is skipped instead of being taken as the answer; the SSID is cleaned of control characters
  before it is logged, the account e-mail is masked in logs, and an unreadable cloud `errorCode` is an error.

## 1.0.0 - 2026-11-28

### Added

- First public release of thirteen plugins, each at version 1.0.0: Google Cast (`cast`), DLNA / UPnP AV (`dlna`),
  ESPHome (`esphome`), UniFi (`unifi`), Zigbee2MQTT (`zigbee2mqtt`), Home Assistant MQTT Discovery
  (`ha-mqtt-discovery`), Midea Air Conditioner (`midea-ac`), NUT UPS (`nut`), RTSP Camera (`rtsp-camera`), Frigate
  detections (`frigate-events`), Notifications (`notifications`), Discord Webhook (`discord-webhook`) and ntfy
  (`ntfy`).
- Built against the Reeve 1.0.0 SDK packages. Every plugin requires Reeve 1.0.0 or later.
- Every release is signed with the official `reeve` publisher key and published to
  `ghcr.io/reeve-iot/reeve-common-plugins/<pluginTypeId>`.
