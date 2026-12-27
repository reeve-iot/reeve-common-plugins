# Operations

How to install, configure, upgrade and troubleshoot the plugins in this repository. Each plugin's README
(linked below) has its configuration fields, permissions and troubleshooting. What works the same way for every
plugin is in the [configuration reference](configuration.md), and known problems in the [FAQ](../faq.md).

## Requirements

- A Reeve host with Reeve SDK 1.16.0 support. Every plugin build declares the `minSdkVersion` it was built against,
  and an older host refuses the install with `sdk_too_old`. A host from before the SDK split rejects the manifest
  outright.
- Network reachability from every backend replica to the device or service the plugin talks to. Any replica may
  become the one that holds the connection.
- For HTTP plugins, a target the backend's egress check allows; see
  [permissions and egress](configuration.md#permissions-and-egress).

## Installing a plugin

1. Open **Plugins → Marketplace** in the Reeve admin UI. Every plugin in the table below is listed in the official
   [Reeve plugin index](https://github.com/reeve-iot/reeve-index), so the marketplace offers it. Install it from
   its card.

   To install by OCI reference instead, add an OCI repository on **Plugins → Repositories** with the registry
   reference `ghcr.io/reeve-iot/reeve-common-plugins/<pluginTypeId>` (no tag), then install a version from it.
   Each version is published as `ghcr.io/reeve-iot/reeve-common-plugins/<pluginTypeId>:<version>`.
2. Review the permissions and hosts the plugin requests, and grant them. What each plugin requests, and why, is in
   the Permissions section of its README; how grants and hosts work is under
   [permissions and egress](configuration.md#permissions-and-egress).
3. Add an instance and fill in its configuration. Some plugins offer a guided setup that checks the target first.

| Plugin | `pluginTypeId` | Configuration |
|---|---|---|
| Android TV and Google TV | `androidtv-remote` | [README](../../src/Reeve.Plugins.AndroidTvRemote/README.md) |
| Apple TV | `apple-tv` | [README](../../src/Reeve.Plugins.AppleTv/README.md) |
| Bambu Lab | `bambu-lab` | [README](../../src/Reeve.Plugins.BambuLab/README.md) |
| Google Cast | `cast` | [README](../../src/Reeve.Plugins.Cast/README.md) |
| DLNA / UPnP AV | `dlna` | [README](../../src/Reeve.Plugins.DLNA/README.md) |
| Denon and Marantz AV receivers | `denonavr` | [README](../../src/Reeve.Plugins.DenonAvr/README.md) |
| Sonos | `sonos` | [README](../../src/Reeve.Plugins.Sonos/README.md) |
| ESPHome | `esphome` | [README](../../src/Reeve.Plugins.ESPHome/README.md) |
| UniFi | `unifi` | [README](../../src/Reeve.Plugins.UniFi/README.md) |
| UniFi Protect | `unifi-protect` | [README](../../src/Reeve.Plugins.UniFiProtect/README.md) |
| Zigbee2MQTT | `zigbee2mqtt` | [README](../../src/Reeve.Plugins.Zigbee2Mqtt/README.md) |
| Home Assistant MQTT Discovery | `ha-mqtt-discovery` | [README](../../src/Reeve.Plugins.HaMqttDiscovery/README.md) |
| Midea Air Conditioner | `midea-ac` | [README](../../src/Reeve.Plugins.MideaAc/README.md) |
| Meross | `meross` | [README](../../src/Reeve.Plugins.Meross/README.md) |
| LG ThinQ | `lg-thinq` | [README](../../src/Reeve.Plugins.LgThinQ/README.md) |
| NUT UPS | `nut` | [README](../../src/Reeve.Plugins.Nut/README.md) |
| Broadlink | `broadlink` | [README](../../src/Reeve.Plugins.Broadlink/README.md) |
| RTSP Camera | `rtsp-camera` | [README](../../src/Reeve.Plugins.RtspCamera/README.md) |
| ONVIF Camera | `onvif` | [README](../../src/Reeve.Plugins.Onvif/README.md) |
| Reolink | `reolink` | [README](../../src/Reeve.Plugins.Reolink/README.md) |
| Samsung Smart TV | `samsungtv` | [README](../../src/Reeve.Plugins.SamsungTv/README.md) |
| HomeKit Device | `homekit-controller` | [README](../../src/Reeve.Plugins.HomeKitController/README.md) |
| Home Connect | `home-connect` | [README](../../src/Reeve.Plugins.HomeConnect/README.md) |
| Frigate detections | `frigate-events` | [README](../../src/Reeve.Plugins.FrigateEvents/README.md) |
| Notifications | `notifications` | [README](../../src/Reeve.Plugins.Notifications/README.md) |
| Discord Webhook | `discord-webhook` | [README](../../src/Reeve.Plugins.DiscordWebhook/README.md) |
| ntfy | `ntfy` | [README](../../src/Reeve.Plugins.Ntfy/README.md) |
| C# Script | `csharp-script` | [README](../../src/Reeve.Plugins.CSharpScript/README.md) (no instance: the plugin adds a workflow block) |

### Signature

Every release is signed with the official Reeve publisher key under the signer label `reeve`. Reeve ships that
key in its trusted-key list, so an install of these plugins is recorded as Verified and the plugin shows the
Verified badge with nothing to configure. The key is listed in Reeve's
[plugin distribution reference](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/reference/plugin-distribution.md#the-official-publisher-key-is-built-in).

An install is recorded as Unsigned instead when the build was packed unsigned (a fork's build, for
example), when an operator revoked the built-in key, or when a managed trusted-key list (`Managed:TrustedKeys`)
omits it. Reeve then asks for confirmation before a first unsigned install, and refuses it outright when
`Plugins:RequireSignature` is on.

## Running several replicas

Every plugin instance loads on every replica. Plugins that keep a connection to a device let only the replica that
holds the device's lease connect, and another replica takes over when the holder stops or fails. A command sent to
any replica runs on the holder. What a replica without the device reports, and what each command outcome means, is
under [replicas](configuration.md#replicas).

## Upgrading

- Upgrade a plugin by installing its newer version, from the marketplace or from the same OCI repository. Plugins
  are versioned independently, so upgrading one never touches another.
- Reeve compares the new version with the installed one first. A change of signing key, signer label, assembly
  name or plugin type id, a dropped signature or broader capabilities stops the update and asks for confirmation.
- A permission that a newer version starts to request is not granted automatically. Grant it on the plugin type;
  until then the feature that needs it does not work.
- A version that requests hosts its installed version did not is held by auto-update until you approve the new
  hosts.
- Install, upgrade and re-grant take effect without a backend restart, including the Discord and ntfy alert
  subscribers. If a subscriber cannot be swapped in place, the install reports Requires restart.
- When you upgrade Reeve itself, install plugin releases built for that Reeve line. A plugin built against a newer
  SDK than the backend is refused at install, so upgrade the backend first.

## Troubleshooting

Start with the instance health in the admin UI. A replica that does not hold the device reports Healthy, so on a
cluster the message to read is the holder's. Then:

- installs and updates that stop with a reason code: Reeve's
  [install failure reasons](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/reference/plugin-distribution.md#install-failure-reasons);
- an outbound call that is denied: the target is outside the granted hosts, or is an address the egress check
  refuses (see [permissions and egress](configuration.md#permissions-and-egress));
- plugin-specific symptoms: the troubleshooting section of the plugin's README, and the [FAQ](../faq.md).
