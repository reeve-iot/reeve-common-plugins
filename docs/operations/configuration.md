# Configuration reference

Each plugin's fields, defaults, permissions and limits are in its README. This page covers what works the same way
for every plugin.

## Permissions and egress

You grant a plugin's permissions and hosts when you install it. The grant is kept per plugin type, so a second
instance does not ask again. A permission marked optional can be left out. The plugin then works without the feature
that needs it; its README says what is lost.

A plugin that speaks HTTP or MQTT reaches only the hosts it was granted. A host entry of the form
`config:<field>:<mode>`, such as `config:Host:host`, means "the address typed into that config field". You grant it
once per plugin type, and each instance then reaches only the address its own configuration names: `url` mode
allows the host and port of a URL, `host` mode a host name or IP literal. An empty field adds no host.
Saving an instance's configuration restarts it on the new address and asks for no new consent, and the plugin itself
cannot change the field.

After the host list, the backend checks the address the host resolves to. LAN addresses (RFC 1918 and `fc00::/7`)
are open to a granted host by default. Loopback, link-local, cloud-metadata, carrier-grade NAT, multicast and
unspecified addresses are refused whatever is typed into a field, unless the operator allowlists that exact address.
Reeve records every refused call in its blocked-egress log. The details are in Reeve's
[outbound HTTP](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/reference/plugins.md#outbound-http) reference.

Plugins that talk to a device over a raw TCP or UDP socket need no permission for it, and neither the host list nor
the address check applies. Each README's Permissions section says which connections the plugin makes.

## Addresses

For HTTP plugins `localhost` and other loopback addresses are refused (see above). For every plugin, enter
an address each replica reaches: a loopback address names the replica itself.

## Secrets

Fields a plugin marks as sensitive (passwords, tokens, keys, webhook URLs that carry a secret) are stored encrypted
and shown masked. Submitting a form with the mask unchanged keeps the stored value. Such a field can also hold a
secret reference instead of the value; see Reeve's
[secret references](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/reference/plugins.md#secret-references-in-plugin-configuration).
The plugins never write a secret into a log line, an error message or a health report.

## Replicas

Every plugin instance loads on every backend replica. Android TV, Apple TV, Bambu Lab, Cast, DLNA, Sonos, ESPHome,
HomeKit, Home Connect, LG ThinQ, Meross, Midea AC, NUT, Broadlink, ONVIF, Reolink, Denon and Marantz, Samsung TV, UniFi
Protect, Zigbee2MQTT and Home Assistant discovery connect to a device, a cloud or the broker only from the replica that
holds its lease. The other replicas wait, and one takes over at its next attempt once the holder stops, or once a failed
holder's lease expires.

A replica that holds nothing reports Healthy. Android TV, Apple TV, Bambu Lab, HomeKit, Home Connect, LG ThinQ, Meross,
NUT, Midea, Broadlink, ONVIF, Reolink, Denon and Marantz, Samsung TV and UniFi Protect add a note that another replica
holds the connection, Zigbee2MQTT and Home Assistant discovery a `Standby:` note, and Cast, DLNA, Sonos and ESPHome
report the count of devices that replica is connected to, which can be zero. The health Reeve shows for an instance
combines the reports of all replicas; see Reeve's [plugin instance
health](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/reference/plugins.md#plugin-instance-health).

A command that reaches a replica without the device connection is run by the backend on the replica that holds it.
UniFi Protect is the exception: every replica sends a command to the console itself.
Reeve retries none of the outcomes:

| Outcome | Message | What to do |
|---|---|---|
| No replica held the device, for example during a failover | "…was NOT executed. It is safe to send it again." (Zigbee2MQTT and Home Assistant discovery: "No replica ran the call…; it is safe to retry.") | Send it again |
| The holder did not confirm in time, or timed out running it | "…It may have been executed." (Zigbee2MQTT and Home Assistant discovery: "…got no answer from its holder; it may have run.") Recorded as timed out | Check the device before repeating a command that is not idempotent |
| The holder ran it and it failed | "…answered … with a failure (…); its log has the reason." | Read the holder's log |
