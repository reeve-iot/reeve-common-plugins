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

### Security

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
