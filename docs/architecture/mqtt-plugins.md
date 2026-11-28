# MQTT plugins

Zigbee2MQTT and Home Assistant MQTT discovery share one connection model, described on this page. The MQTT rules
that apply to every plugin are in [plugin conventions](plugin-conventions.md#mqtt). Each plugin's topics and timings
are on its reference page, and its configuration and troubleshooting in its README. Frigate detections uses the same host MQTT
connection with a model of its own, described on [its reference page](../reference/frigate-events.md).

## The host owns the connection

The backend creates the MQTT connection for the plugin. It derives a client id unique to the replica, the plugin
instance and the connection's role, reconnects with back-off, resubscribes after a reconnect, and publishes the
plugin's birth message only once resubscription has completed. The client id is not configurable.

Opening the connection does not wait for the broker. A broker that cannot be reached, or that refuses the login or
the TLS handshake, leaves the connection retrying in the background, and the backend logs `connect failed` warnings.
Opening fails at once only when the backend refuses to create the connection, for example because the broker's host
is not granted.

Both plugins connect to the broker the owner typed into `Host`. They request `mqtt.outbound` with the host token
`config:Host:host`. Reeve runs no broker, and a loopback `Host` is refused, because loopback addresses are closed to
plugin egress.

## Who connects and ingests

Each instance takes one ingest lease (`mqtt-ingest`). Only the replica that holds it opens a broker connection,
subscribes every topic as a broadcast subscription, ingests, keeps the device registry and publishes commands. The
other replicas hold no connection.

The holder watches the lease and probes it on an interval. A lost lease or a failed probe closes the connection and
clears the registry. The holder keeps the lease while its broker link is down. A stopped instance releases its
lease, so another replica takes over at its next attempt. A new holder rebuilds its registry from the retained
messages on the broker, and canonical commands fail until it has.

A command or a Resync that reaches a follower is carried by the backend to the holder
(`IPluginConnectionOwnership.SendDeviceCommandToHolderAsync`, `TriggerResyncOnHolderAsync`) and runs there. The
plugin never retries a forwarded call. A follower answers Redescribe with `NotOwner`.

Health is reported per replica:

| Replica | Health |
|---|---|
| Holds the lease, broker link not up | Degraded, `Connecting to MQTT broker <host>:<port>.`, for as long as the broker cannot be reached or refuses the connection |
| Holds the lease, connected | Healthy, `Connected to <host>:<port>.`, unless the plugin reports a problem of its own |
| Took the lease, but the backend refused to create the connection | Unhealthy, `Could not connect to the MQTT broker <host>:<port>: …`. The lease is released and taken again later. Home Assistant discovery is also Unhealthy, with the reason, when it cannot read its stored channel map |
| Does not hold the lease | Healthy, with a `Standby:` note |

## Commands

Commands are published at least once and never retained. They carry a message expiry (`CommandExpirySeconds`), so
a command the broker delivers late cannot actuate minutes later. The expiry takes effect only when MQTT 5 is
negotiated (`UseMqtt5`).
