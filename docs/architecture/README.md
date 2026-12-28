# Architecture

## Purpose and scope

This repository holds the in-process plugins for the Reeve backend. A plugin is a .NET assembly that the backend loads
into its own process: no sidecar container and no code in the frontend. Each plugin talks to one kind of device or
service (Android TV, Apple TV, Cast, DLNA, Sonos, ESPHome, UniFi, UniFi Protect, Zigbee2MQTT, Home Assistant MQTT
discovery, Midea air conditioners, Bambu Lab printers, Broadlink remotes, Meross devices, Home Connect and LG ThinQ
appliances, Denon and Marantz receivers, NUT UPS servers, RTSP cameras, ONVIF cameras, Samsung TVs, Frigate), delivers
notifications (webhook, email and push, Discord, ntfy) or provides a workflow block (C# Script). Every plugin describes
its configuration with a schema and its views with server-driven UI, so the Reeve frontend needs no plugin-specific
code.

The plugins live in one repository so that one SDK version covers all of them and a breaking SDK change fails the
whole set at once. Releases stay independent: every plugin has its own version and its own OCI artifact.

The backend, the plugin SDK, the media plane and the plugin index live in other Reeve repositories.

## Context

```text
Reeve backend
  loads each plugin instance into its own load context
  provides the host facade: connection-ownership lease, device event sink, outbound HTTP, MQTT, settings, storage
        ▲                                        ▲
        │ NuGet: Reeve.PluginAbstractions,       │ OCI artifact per plugin
        │ Reeve.PluginAuthoring, Reeve.Contracts,│ ghcr.io/reeve-iot/reeve-common-plugins/<pluginTypeId>:<version>
        │ Reeve.Ble.Decoding,                    │
        │ ReeveWorkflow.Abstractions             │
reeve-common-plugins (this repository) ──────────┘
```

- The plugins depend only on the published Reeve packages from nuget.org: `Reeve.PluginAbstractions`,
  `Reeve.PluginAuthoring`, `Reeve.Contracts`, `Reeve.Ble.Decoding`, `ReeveWorkflow.Abstractions`, and the test-only
  `Reeve.PluginAuthoring.TestKit`. They never reference the backend's own assemblies, so they build without its
  source.
- The backend installs a plugin from its OCI reference. The official plugin index lists the released plugins, so
  the backend's marketplace offers them.
- Camera pictures are served by Reeve's media plane, not by a plugin.

## Building blocks

| Block | Where | Role |
|---|---|---|
| Plugin project | `src/Reeve.Plugins.<Name>/` | One assembly: factory, plugin class, configuration parser, protocol client, canonical mapper, and the `reeve-plugin.json` manifest |
| Shared source | `src/Shared/` | Source files linked into several plugin projects and compiled into each plugin's own assembly |
| Plugin tests | `tests/Reeve.Plugins.<Name>.Tests/` | Unit tests against in-process fakes; the `*.IntegrationTests.Docker` suites drive real servers in containers |
| Package versions | `Directory.Packages.props` | One version line for all Reeve SDK packages (Central Package Management) |
| Packer | `reeve-plugindev pack` | Publishes the `net11.0` build, strips host-shared assemblies, signs it and writes the manifest and the layer |
| Notices generator | `tools/third-party-notices/` | Writes each plugin's `THIRD-PARTY-NOTICES.md` at publish |

A plugin has one internal shape: a factory (type id, configuration schema, requested permissions and hosts), a
plugin instance (lifecycle, health, commands), a protocol client (framing, handshake, reconnect), and a canonical
mapper or state parser that turns vendor values into Reeve's canonical device model. Per-plugin details are in
[reference](../reference/README.md).

## Runtime model

- The backend runs active-active: every plugin instance loads on every replica. Discovery runs everywhere. A
  plugin that keeps a connection to a device connects only on the replica that holds the device's
  connection-ownership lease (see [multiple replicas](plugin-conventions.md#multiple-replicas)).
- Every instance loads into its own load context. Only the SDK assemblies are shared with the host.
- A plugin reaches the host only through the host facade. A gated capability is present only when the plugin
  requested the permission and the operator granted it.
- A plugin publishes a device descriptor (what the device can do) and a typed state. Each publication replaces
  the previous one.
- Time-series readings are keyed by source time, and every replica that hears a reading must derive the same key
  (see [source time](plugin-conventions.md#source-time)).

What a plugin has to get right within this model is in [plugin conventions](plugin-conventions.md).

## Where the details are

| Topic | Page |
|---|---|
| Permissions and hosts, replicas, load contexts, devices and state, MQTT, source time, reported keys | [plugin-conventions.md](plugin-conventions.md) |
| MQTT plugins: the host connection, the ingest lease, commands | [mqtt-plugins.md](mqtt-plugins.md) |
| Notification plugins: alert subscribers, setup checks | [notifications.md](notifications.md) |
| One page per plugin | [reference](../reference/README.md) |
