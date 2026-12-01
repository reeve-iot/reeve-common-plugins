# Changelog

All notable changes to this project are documented in this file. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

A release of every plugin has a section `## X.Y.Z - YYYY-MM-DD`; a release of one plugin has a section
`## <pluginTypeId> X.Y.Z - YYYY-MM-DD`.

## Unreleased

### Changed

- Every plugin is built against the Reeve 1.1.0 SDK packages (`Reeve.PluginAbstractions`, `Reeve.PluginAuthoring`,
  `Reeve.Contracts`, `Reeve.Ble.Decoding`) and `ReeveWorkflow.Abstractions` 1.2.0, so its builds declare
  `minBackendVersion` 1.1.0 and require Reeve 1.1.0 or later.
- Releases are packed with `Reeve.PluginDev` 1.1.0, whose signature covers every file of a build
  (`reeve-build-v1:`), not only the entry assembly.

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
