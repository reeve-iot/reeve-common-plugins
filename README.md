# Reeve common plugins

In-process plugins for [Reeve](https://github.com/reeve-iot/reeve), the self-hosted home automation platform.
Each plugin is a .NET assembly that the Reeve backend loads into its own process, with no sidecar container.
Every plugin is released on its own as a signed OCI artifact.

Documentation and the product overview: [reeve-iot.dev](https://reeve-iot.dev).

## Plugins

| Plugin | `pluginTypeId` | Kind | Talks to | Docs |
|---|---|---|---|---|
| Android TV and Google TV | `androidtv-remote` | input | an Android TV or Google TV over the Android TV Remote protocol (TLS, found by mDNS) | [README](src/Reeve.Plugins.AndroidTvRemote/README.md) |
| Apple TV | `apple-tv` | input | an Apple TV over its Companion and AirPlay 2 protocols | [README](src/Reeve.Plugins.AppleTv/README.md) |
| Bambu Lab | `bambu-lab` | input | a Bambu Lab 3D printer over its local MQTT interface (TLS); the camera is served by Reeve's media plane | [README](src/Reeve.Plugins.BambuLab/README.md) |
| Google Cast | `cast` | input | Chromecast and Nest devices over the Cast protocol (TLS, found by mDNS) | [README](src/Reeve.Plugins.Cast/README.md) |
| DLNA / UPnP AV | `dlna` | input | UPnP media renderers (SSDP and SOAP) | [README](src/Reeve.Plugins.DLNA/README.md) |
| Denon and Marantz AV receivers | `denonavr` | input | a Denon or Marantz network AV receiver over its local HTTP and telnet interface | [README](src/Reeve.Plugins.DenonAvr/README.md) |
| Sonos | `sonos` | input | Sonos speakers on the local network (SSDP and UPnP SOAP) | [README](src/Reeve.Plugins.Sonos/README.md) |
| ESPHome | `esphome` | input | ESPHome nodes over the native API, and BLE sensors through their Bluetooth proxy | [README](src/Reeve.Plugins.ESPHome/README.md) |
| UniFi | `unifi` | input | a UniFi controller's local network API | [README](src/Reeve.Plugins.UniFi/README.md) |
| UniFi Protect | `unifi-protect` | input | a UniFi Protect console's integration API: cameras, doorbells, floodlights and sensors | [README](src/Reeve.Plugins.UniFiProtect/README.md) |
| Zigbee2MQTT | `zigbee2mqtt` | input | a Zigbee2MQTT bridge through its MQTT broker | [README](src/Reeve.Plugins.Zigbee2Mqtt/README.md) |
| Home Assistant MQTT Discovery | `ha-mqtt-discovery` | input | devices that announce themselves with Home Assistant MQTT discovery | [README](src/Reeve.Plugins.HaMqttDiscovery/README.md) |
| Midea Air Conditioner | `midea-ac` | input | a Midea air conditioner over its LAN protocol (TCP) | [README](src/Reeve.Plugins.MideaAc/README.md) |
| Meross | `meross` | input | a Meross plug, switch, light, garage door opener, roller shutter, thermostat or hub over its local HTTP interface | [README](src/Reeve.Plugins.Meross/README.md) |
| LG ThinQ | `lg-thinq` | input | LG appliances (air conditioners, air purifiers, dehumidifiers, hoods, refrigerators, kimchi refrigerators, washers, dryers) through LG's official ThinQ Connect cloud API | [README](src/Reeve.Plugins.LgThinQ/README.md) |
| NUT UPS | `nut` | input | a UPS through a NUT `upsd` server (TCP) | [README](src/Reeve.Plugins.Nut/README.md) |
| Broadlink | `broadlink` | input | Broadlink universal remotes, plugs, power strips and sensors over their LAN protocol (UDP) | [README](src/Reeve.Plugins.Broadlink/README.md) |
| RTSP Camera | `rtsp-camera` | input | an RTSP camera, served by Reeve's media plane; pan and tilt over ONVIF | [README](src/Reeve.Plugins.RtspCamera/README.md) |
| ONVIF Camera | `onvif` | input | an ONVIF camera over HTTP: streams, events, pan, tilt, zoom and relays; the picture through Reeve's media plane | [README](src/Reeve.Plugins.Onvif/README.md) |
| Reolink | `reolink` | input | a Reolink camera, doorbell or recorder over its local HTTP API; the picture through Reeve's media plane | [README](src/Reeve.Plugins.Reolink/README.md) |
| Samsung Smart TV | `samsungtv` | input | a Samsung TV with Tizen over its local remote-control WebSocket and UPnP | [README](src/Reeve.Plugins.SamsungTv/README.md) |
| HomeKit Device | `homekit-controller` | input | a HomeKit accessory or bridge over the HomeKit Accessory Protocol (IP, found by mDNS) | [README](src/Reeve.Plugins.HomeKitController/README.md) |
| Home Connect | `home-connect` | input | the appliances of a Home Connect account (Bosch, Siemens, Neff and others) through the official cloud API | [README](src/Reeve.Plugins.HomeConnect/README.md) |
| Frigate detections | `frigate-events` | input | a Frigate NVR over MQTT, reporting onto a camera already in Reeve | [README](src/Reeve.Plugins.FrigateEvents/README.md) |
| Notifications | `notifications` | output | webhooks, email (SMTP) and mobile push (FCM, APNs) | [README](src/Reeve.Plugins.Notifications/README.md) |
| Discord Webhook | `discord-webhook` | output, workflow block | Discord webhooks | [README](src/Reeve.Plugins.DiscordWebhook/README.md) |
| ntfy | `ntfy` | output, workflow block | an ntfy server (ntfy.sh or self-hosted) | [README](src/Reeve.Plugins.Ntfy/README.md) |
| C# Script | `csharp-script` | workflow block | runs a workflow's C# scripts, which reach Reeve through the script host as the workflow's owner | [README](src/Reeve.Plugins.CSharpScript/README.md) |

## Requirements

A Reeve host with Reeve SDK 1.16.0 support. Every build declares `minSdkVersion` 1.16.0, so an older host refuses to
install it, and a host verifies only ML-DSA-65 signatures.

## Installation

Every plugin in the table is listed in the official [Reeve plugin index](https://github.com/reeve-iot/reeve-index),
so it appears in the **Plugins → Marketplace** page of the Reeve admin UI. Install it from there.

To install a plugin by its OCI reference instead, add an OCI repository on **Plugins → Repositories** with the
registry reference `ghcr.io/reeve-iot/reeve-common-plugins/<pluginTypeId>` (no tag) and pick a version. A release
is published as `ghcr.io/reeve-iot/reeve-common-plugins/<pluginTypeId>:<version>`, for example
`ghcr.io/reeve-iot/reeve-common-plugins/nut:1.0.0`.

Every release is signed (ML-DSA-65) with the official `reeve` publisher key, which Reeve trusts out of the box, so
an install shows as Verified. The [operations guide](docs/operations/README.md) covers permissions, configuration,
upgrades and troubleshooting.

## Building and testing

You need the .NET 11 SDK. The Docker integration suites also need a Docker daemon.

```bash
dotnet build ReeveCommonPlugins.slnx -c Release
dotnet test ReeveCommonPlugins.slnx -c Release --filter "FullyQualifiedName!~IntegrationTests"
```

See [CONTRIBUTING.md](CONTRIBUTING.md) for the test suites, the plugin layout and how a release is cut.

## Documentation

- [docs/README.md](docs/README.md): index
- [Operations](docs/operations/README.md): installing, permissions, configuration, upgrading, troubleshooting
- [FAQ](docs/faq.md): known problems and their fixes
- [Architecture](docs/architecture/README.md): how the plugins are built and the rules they follow
- [CHANGELOG.md](CHANGELOG.md)

## Licence

MIT, see [LICENSE](LICENSE). Third-party code and the notices file each plugin ships are described in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
