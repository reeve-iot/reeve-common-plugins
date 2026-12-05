# Plugin conventions

What a plugin in this repository has to get right to work in Reeve. A plugin that gets one of these wrong usually
still builds and passes its tests, and then misbehaves quietly: a feature that is absent, a reading stored twice, a
command reported as sent when it was not.

## Permissions and hosts

A gated capability is declared twice: in `permissions` and `hosts` of `reeve-plugin.json`, which the operator sees
and grants at install, and in the factory's `RequestedPermissions` and `RequestedHosts`. The backend hands a plugin
only what the operator granted and the factory requests, so a permission missing from either side never reaches
the plugin: its facade resolves to null and the feature does nothing. Keep the two lists identical. A plugin
without a permission it needs reports a health message naming it instead of throwing.

`http.outbound` always needs a host list. A factory that requests either without one is rejected
when the backend loads it, and the plugin type never registers. The backend log then has a "failed manifest
validation" warning and the audit log a `plugin.load.rejected` entry.

Pick the host list by where the target comes from:

| Target | Host list |
|---|---|
| A fixed service (the Midea cloud, Discord, FCM, APNs) | The exact host names |
| An address the owner types into one config field (a controller URL, a broker, a webhook) | A token from `PluginHostTokens.FromConfig`: `config:<field>:url` for an absolute URL, `config:<field>:host` for a host name or IP literal |
| Targets found at runtime, or a service that a workflow block or alert subscriber reaches | `"*"`, on its own |

Each instance resolves a `config:` token against its own configuration, so it reaches only the address its owner
typed. Workflow blocks, alert subscribers and config or repair flows run without instance configuration, so a token
grants them nothing. Reeve's
[config host tokens](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/reference/plugins.md#config-host-tokens)
reference has the field and value rules.

The backend checks every address that plugin HTTP resolves to, after the host list; see Reeve's
[outbound HTTP](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/reference/plugins.md#outbound-http) rules. Raw
TCP and UDP sockets, MQTT broker connections included, need no permission and pass neither check.

## Multiple replicas

The backend runs active-active, and every plugin instance loads on every replica. Discovery runs everywhere, so a
plugin that keeps a connection to a device takes the connection-ownership lease (`IPluginConnectionOwnership`) for
that device before it opens the socket. The lease needs no permission.

A refused lease means "not now": a peer holds the device, or this replica is not serving yet. Retry on a bounded,
jittered interval until the device connects or the plugin stops, with one retry loop per device. While connected,
probe the lease on an interval and drop the connection when it is lost or the probe throws, because unknown
ownership must not be read as ownership. Dropping a connection releases the lease, so a peer can take the device at
once. A reconnect keeps the lease.

Losing the lease is not an outage. The old holder closes its socket without marking the device offline, and the new
holder publishes the state. A replica that holds no device reports Healthy, not Degraded: when no replica owns the
instance, the backend shows the worst report, so Degraded followers would mark every instance as degraded.

`SendDeviceCommandAsync` returns a bare `Task`, so returning without an exception means the command went out. A
replica without the device connection forwards the command with
`IPluginConnectionOwnership.SendDeviceCommandToHolderAsync` (and a resync with `TriggerResyncOnHolderAsync`), using
the lease's resource id. The command path only reads whether this replica holds the lease, and never takes or
releases one. The plugin retries no forwarded call, because one that may have run must not run twice.
`src/Shared/HolderCommand.cs` maps the holder exceptions to what the operator sees: a call that ran nowhere becomes
a failure that is safe to resend, and an unconfirmed call or a timeout on the holder becomes a `TimeoutException`.
[Replicas](../operations/configuration.md#replicas) lists the messages.

## Load contexts

Every instance loads into its own load context, and a workflow block or alert subscriber lives in another. Only the
SDK assemblies are shared, so `instance is MyPlugin` is false. Find an instance by its type name or an SDK
interface, and read its configuration through the `settings` permission. An alert subscriber's constructor may ask
only for `IPluginHostServices`, `ILoggerFactory` or `ILogger<T>`. Anything else fails its activation, and it never
receives an alert.

Stopping a plugin closes or cancels its sockets. A worker parked on a socket read keeps the load context alive, and
the plugin can then not be updated without restarting the backend. Teardown swallows its own errors, so a stop always
completes and the original fault stays visible.

A plugin is constructed even when its configuration is wrong. Capture the error and report it as `NotConfigured`
health, where the operator sees it.

## Devices and state

A capabilities push replaces what is stored, so always publish the complete descriptor and the complete typed
state. A replica that has not yet learned part of a device's state does not publish over another replica's answer.
A multi-value command resolves every value before it sends the first, so a refused command is never half applied.
A command that restates a device's whole state starts from the last reading, not from defaults.

Vendor values stay out of the canonical model. One vendor-to-canonical table per plugin serves both discovery and
state parsing. Outbound maps are written separately rather than inverted, and a canonical token without a wire form
cannot be commanded. An advertised value with no canonical mapping is left out of the descriptor, and an
unrecognised reading is reported as absent. Convert units with the same helper for the range and for the live value.

Absence is not zero. Declare a capability only when the device advertises it, and leave a missing or non-numeric
reading null: a published 0 W would be summed by a utility meter.

Numbers that stored data points at are append-only: ESPHome and Home Assistant switch channel numbers, and the
1-based index of a Zigbee2MQTT gang. A new entry takes the next unused number, and nothing is renumbered.

## Settings

A setting that is only too eager, such as a poll interval below the device's floor, is raised to the floor with a
warning. A setting that is ambiguous or unsafe, such as an address that reads differently as octal, is refused.

Credentials, keys and tokens never appear in a log line, an exception message or a health report. A validation
message names what was wrong with a value, never the value.

## MQTT

A broker never delivers retained messages to a shared subscription, so retained control and availability topics are
subscribed as broadcast. A plugin that merges a device's state from several topics ingests on one replica that holds
a lease; see [MQTT plugins](mqtt-plugins.md). A status topic that several replicas share is published by the lease
holder only, because one replica's last will would mark it offline for all. Only commands carry a message expiry.
Retained birth and resync messages do not.

## Source time

A reading's source time (`LastUpdateUtc`, an event's observed-at time) decides which telemetry row the host stores,
and every replica that hears the reading must pass the same time. Use the device's own clock when it sends one, such
as Zigbee2MQTT's `last_seen` or a frame's timestamp. Use the receipt time only where exactly one replica hears each
message: a lease-gated connection or a shared subscription. A relayed reading, such as a BLE advertisement from a
proxy, is a receipt time too. On a path where every replica hears the message, leave the time null, and the host
treats the copies as one reading.

## Reported keys

`CanonicalDevice.ReportedKeys` names the numeric capability keys that the arriving message itself carried. A series
that a DeltaUsage meter sums is stored even when it equals the previous value, but only when the message reported
that key. With the set null, every series is stored on change only.

Set it when your plugin widened the state beyond the message, for example by merging topics or by a heartbeat, so an
unchanged delta is not counted again on every publish. Leave it null when the message is already the whole state, or
when the route cannot tell a reading from a replay. Report nothing for a retained message
(`MqttInboundMessage.Retain`), a connect dump or a polled state, so a failover does not count every meter again.
Zigbee2MQTT republishes a device's merged state on every report, so its plugin reports nothing.

## Build and packaging

Every project targets `net11.0` and is compiled with runtime async, so the plugins load only into a backend on
.NET 11. `reeve-plugindev pack` strips the host-shared assemblies from the layer, as listed by
`HostSharedAssemblies.txt` in the restored `Reeve.PluginAbstractions` package, and derives each build's
`minBackendVersion` from the SDK version it was built against.
It also writes the `declared` section of the packed manifest, which the backend registers a native plugin from.
`permissions`, `hosts`, `deviceTypes` and the other hand-written members of the source manifest are not compared with
the code, so keep them in step as listed in [CONTRIBUTING](../../CONTRIBUTING.md#writing-a-plugin).
