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
