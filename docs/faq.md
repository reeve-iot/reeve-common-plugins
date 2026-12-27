# FAQ

Problems that come up with more than one plugin, or come up often. Each plugin's README has a troubleshooting
section for the rest.

## Problems

### A plugin refuses to install on my Reeve

**Cause.** The release needs a newer Reeve. Every build declares the lowest Reeve SDK it needs (`minSdkVersion`,
refused as `sdk_too_old`), and a build that references a newer Reeve SDK assembly than the backend provides is
refused at pre-flight (`preflight_assembly_missing`). Every release is built against Reeve SDK 1.14.1 and requires a
host with SDK 1.14.1 support. A host from before the SDK split rejects the manifest outright.

**Fix.** Upgrade Reeve.

### An HTTP or MQTT plugin cannot reach a service on the Reeve machine

**Cause.** Loopback addresses such as `localhost` and `127.0.0.1` are closed to plugin HTTP. An MQTT plugin connects
to a loopback broker, but `localhost` names the replica itself, so it reaches a broker only where one runs beside
every replica.

**Fix.** Enter the service's network address, one every backend replica can reach, and grant its host.

### Zigbee2MQTT or Home Assistant discovery stays Degraded with "Connecting to MQTT broker"

**Cause.** The replica that holds the ingest lease cannot get a broker connection: the broker is unreachable, or it
refuses the login or the TLS handshake. The plugin keeps retrying, and logs `Connecting failed` warnings. Unhealthy
with "Could not connect to the MQTT broker" instead means the plugin could not build its client, usually because the
CA file in `CaFile` cannot be read.

**Fix.** Check `Host`, `Port`, the credentials and the TLS settings against the broker, and that every replica can
reach it. For Zigbee2MQTT, Unhealthy with "Bridge state reported '…'" means the broker works and Zigbee2MQTT itself
reports that it is not online. Healthy with no devices usually means a wrong `TopicPrefix`. See
[MQTT plugins](architecture/mqtt-plugins.md#who-connects-and-ingests).

### System alerts do not arrive

**Cause.** One of:

- A Notifications or ntfy instance gets alerts from Reeve's alert delivery only when it is selected in the alert
  delivery settings.
- Discord forwards alerts only with both the `settings` and the `http.outbound` permission, and logs a warning
  naming them when one is missing.
- An ntfy instance with *Forward system alerts* turned off forwards none.
- Info alerts are never forwarded by Discord or ntfy.
- More than 256 alerts were waiting, and the newest were dropped with a warning.

**Fix.** Select the instance for alert delivery or check its permissions and settings, then look for a warning from
`DiscordAlertSubscriber` or `NtfyAlertSubscriber` in the backend log.

### A camera plugin shows no picture

**Cause.** Reeve's media plane is not deployed. The plugin and the camera still report healthy, because they
describe the plugin, not the picture.

**Fix.** Deploy the media plane (`cameras.mediaPlane.enabled` in the Reeve Helm chart); see Reeve's
[media plane guide](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/operations/media-plane.md).

### The Midea air conditioner drops off Wi-Fi

**Cause.** It was polled faster than its firmware allows. The plugin keeps to the unit's minimum poll interval, so
this usually means another tool polls the unit too.

**Fix.** Power-cycle the unit and stop the other poller. See the
[Midea README](../src/Reeve.Plugins.MideaAc/README.md).

### An ESPHome node shows an encryption status instead of connecting

**Cause.** The node has `api: encryption: key:` in its YAML, and the plugin has no key for it, or the wrong one.

**Fix.** Run the instance action *Set node API encryption key* with the node id from the Observed devices view and
the base64 key from the node's YAML. Each status is explained in the
[ESPHome README](../src/Reeve.Plugins.ESPHome/README.md).

### A device removed from Zigbee2MQTT stays in Reeve

**Cause.** The lease holder removes only devices it knows from its own `bridge/devices` snapshots. A device removed
while no replica was listening, or just before a restart or failover, is unknown to the new holder, so nothing
removes it.

**Fix.** Delete the device in Reeve.

## Questions

### Why does setting up an ntfy instance publish a message?

ntfy cannot confirm that the server accepts publishing to the topic without a real publish, so the setup sends one
message. The Discord setup only reads the webhook and posts nothing. See
[setup checks](architecture/notifications.md#setup-checks).

### Where are the details of one plugin?

In its README under `src/Reeve.Plugins.<Name>/` and on its [reference](reference/README.md) page.
