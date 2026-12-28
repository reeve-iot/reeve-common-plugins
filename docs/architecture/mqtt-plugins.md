# MQTT plugins

Zigbee2MQTT and Home Assistant MQTT discovery share one connection model, described on this page. The MQTT rules
that apply to every plugin are in [plugin conventions](plugin-conventions.md#mqtt). Each plugin's topics and timings
are on its reference page, and its configuration and troubleshooting in its README. Frigate detections uses the same
client with a model of its own, described on [its reference page](../reference/frigate-events.md).

## The plugin owns the connection

Each of the three MQTT plugins connects with its own [MQTTnet](https://github.com/dotnet/MQTTnet) client, built
from the sources in `src/Shared/Mqtt` that each project compiles in; the backend provides no MQTT client and runs no
broker. The client derives a client id unique to the replica
(`IPluginHostServices.ReplicaId`), the plugin instance and the connection's role, reconnects with back-off,
resubscribes after a reconnect, and publishes the plugin's birth message only once resubscription has completed. When
a birth and a will share a topic, the client also watches it and answers the will's payload, such as a previous
holder's late `offline`, with the birth again. Closing the connection publishes the will's payload before it
disconnects. The client id is not configurable.

Opening the connection does not wait for the broker. A broker that cannot be reached, or that refuses the login or
the TLS handshake, leaves the connection retrying in the background, and the plugin logs `Connecting failed`
warnings. Opening fails at once only when the client cannot be built, for example because the CA file cannot be
read. With TLS on, the broker's certificate is checked against the CA file when one is set and otherwise against
the backend's trust (`IHostTlsTrust`). The backend process never resumes a TLS session, so neither does the client.

Both plugins connect to the broker the owner typed into `Host`. They request no permission and no host for it: the
connection is the plugin's own socket, so neither the backend's host list nor its address check applies. The plugin
connects to whatever address the owner typed, a loopback one included.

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
| Holds the lease, the broker refuses the login | Degraded, `The MQTT broker <host>:<port> refuses the login. Check the user name and password.` The plugin keeps trying, at most about once a minute after the first attempts |
| Holds the lease, the broker does not accept the MQTT version | Degraded, `The MQTT broker <host>:<port> does not accept MQTT …`, with the way to set `UseMqtt5` |
| Holds the lease, connected, the broker refuses subscriptions | Degraded, `Connected to <host>:<port>, but the broker refuses <n> subscription(s) …`. The log names the topics, and the plugin asks for them again |
| Holds the lease, connected | Healthy, `Connected to <host>:<port>.`, unless the plugin reports a problem of its own |
| Took the lease, but the client could not be built | Unhealthy, `Could not connect to the MQTT broker <host>:<port>: …`. The lease is released and taken again later. Home Assistant discovery is also Unhealthy, with the reason, when it cannot read its stored channel map |
| Does not hold the lease | Healthy, with a `Standby:` note |

## Device availability

Zigbee2MQTT and Home Assistant MQTT discovery report every device they know as offline when the broker link drops and
the client cannot restore it at once. A drop that the first attempt repairs changes nothing. A broker that vanishes
without closing the connection is noticed only when the keep-alive and that first attempt time out.

When the link returns, the devices are reported online before the client subscribes again, so a retained availability
message that follows still decides. A device whose own availability said offline stays offline through the outage, and
neither a retained state nor a new discovery message brings it back. Redescribe answers `Unreachable` while the link is
down.

The devices of a Zigbee2MQTT bridge are also offline while its `bridge/state` is not `online`, and return with it in the
same way. A returning broker does not bring them back while the bridge is still offline. A live message from a device is
believed over the state of the bridge, so a stale `offline` cannot hold a working device back.

A replica that starts while the broker is down knows no devices yet, so they keep the availability Reeve last stored
until the broker returns. Losing the lease or stopping the instance reports nothing.

## Commands

Commands are published at least once and never retained. They carry a message expiry (`CommandExpirySeconds`), so
a command the broker delivers late cannot actuate minutes later. The expiry takes effect only with
MQTT 5 (`UseMqtt5`). The plugins speak MQTT 3.1.1 otherwise. With MQTT 5 the broker also reports a command that it does
not allow, and the command fails; with 3.1.1 the protocol has no such answer.
