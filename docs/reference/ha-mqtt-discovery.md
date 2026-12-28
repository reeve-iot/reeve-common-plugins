# Home Assistant MQTT Discovery internals

Configuration, supported config forms and troubleshooting are in the
[plugin README](../../src/Reeve.Plugins.HaMqttDiscovery/README.md). The connection model this plugin shares
with Zigbee2MQTT, including how commands and Resync reach the lease holder, is in
[MQTT plugins](../architecture/mqtt-plugins.md).

## Connection model

| Step | Behaviour |
|---|---|
| Acquire | A replica without the lease tries every 10 s; one that has just lost it tries again at once. |
| Open | The holder loads the stored channel map before it subscribes. If the map cannot be read, it does not ingest: it reports Unhealthy, releases the lease and retries after 10 s. A corrupt map is logged and replaced by a new one. |
| Hold | The holder watches the lease's `Lost` signal and probes it every 5 s; a failed probe counts as lost. |
| Lease lost or Stop | The connection closes, pending settle and flush work is cancelled, and the registry, buffered configs and state cache are cleared. Stop releases the lease. |

Redescribe answers `NotOwner` on a follower; on the holder it returns the latest discovery record,
`NotSupported` before the first config or while the device is still buffered, and `Unreachable` for an unknown
device. It never contacts the broker.

## Topics

Discovery is subscribed on `<prefix>/+/+/config` and `<prefix>/+/+/+/config`. Each registered component
adds its state, availability and per-feature topics. Every subscription is broadcast at QoS 1: discovery
configs and availability are retained, and a broker does not deliver retained messages to a shared
subscription.

Commands are published at QoS 1, never retained, with the configured message expiry. The retained birth and
will on `<DiscoveryPrefix>/status` carry no expiry.

Each component follows its own availability topics. The last answer of every topic is kept, and the component's
`availability_mode` combines them. A topic that carries both availability and state is read for both.

## Settling

Retained configs, and live configs of a device that is still buffered, are held back and registered per device
in one batch. All buffered devices settle together once no config has been buffered, for any device, for
`RetainedConfigSettleSeconds`; a device also settles `RetainedConfigSettleMaximumSeconds` after its own first
buffered config. A live config for a device that is not buffered is registered at once.
A removal takes effect at once, also while its device is being registered from the batch: the device is then published
without the removed component, or not at all when none is left. A device whose configs are all removed before it is registered is reported to Reeve as
removed when the batch settles, because an earlier lease term may have published it; Reeve ignores the report for a device
it does not know.

A device that is removed on the broker while no replica is connected, or whose removal reaches a replica that loses the
lease before the device settles, stays in Reeve: the broker keeps nothing that tells of the removal. Delete it in Reeve.

## Components and their topics

Every component is kept with the config topic it came from; which topic counts when several describe one is in the README.
The configs that do not count are kept too, subscribe to nothing and count towards the component limits. A device is
reported as removed only when no topic describes a component of it any more and none of its configs is still buffered.
The new components of a device-based config are registered before the dropped ones go, so a config that replaces more
than 256 components at once is complete only after the next connect.

`{"migrate_discovery": true}` releases the components of its topic: they stay registered without a topic, so an empty
payload no longer removes them and the next config that describes them takes their place. Home Assistant unloads them
instead. While the configs settle there is nothing registered to release, so the buffered config is dropped, and the
device is not reported as removed until another config of it has been registered.

A device is handed to Reeve by one caller at a time. A change that arrives while Reeve is taking its device does not wait:
the device is handed over once more afterwards, as it is then. When it has changed again by then, it waits for the next
retry, so the other devices get their turn. A live config or removal of a device that is not being
handed over waits only for its own hand-over.

## Channel numbers

The channel map is stored in the instance's settings under `ha-mqtt-discovery-channel-numbers`, keyed by device
and then by channel identity (`unique_id`, else object id). The numbering rule is in the README. The holder
merges the stored map before every save, so a number another lease term wrote is kept.

A device is published only once its channel numbers match the last map the holder saved or read, whether it comes
from a settled flush, a retried flush, a live config or a component removal. A settled device whose new numbers
cannot be saved stays buffered and the holder reports Degraded
(`<n> device(s) wait for their channel numbers to be saved`); its state still flows with the unsaved numbers. A
device stops counting toward Degraded once any save stores its numbers. A save or a publication that fails is retried
on a backoff from 100 ms doubling to 30 s, and a retry that makes progress starts the backoff again. A
removal is retried the same way. A failed publication does not change health.

A save by another writer of the map, such as a late save by the previous lease holder, can make the merge move a
channel the holder already numbered, when the other writer stored a different number for it or took its number.
A registered device was built with the old number, so the holder refuses it: it logs an error naming the device,
drops it from ingest, publishes nothing for it, refuses its commands and ignores its configs, unsubscribes from the
topics only it read, and reports Degraded
(`<n> device(s) were renumbered by another writer of the channel map …`). Restarting the instance, or the lease
moving, rebuilds the device from the saved numbers, so a channel the holder had published under its old number moves
to the saved one. The host keeps the device as last published, with its last state. A removal config for a refused
device is ignored like its other configs, so a device deleted on the broker while it is refused stays in Reeve after
the restart; delete it there. A device that is not registered when the merge moves its numbers is built later from
the moved numbers and is not refused. The conflict looks the same from both writers, so a late writer that has lost the lease may refuse
the device as well until it closes its connection.

## Command routes

The command route keeps the device's own payloads, including a cover's stop payload, which has its own slot.

Lock and cover tokens are positional (lock: locked, unlocked, jammed; cover: open, close, stop), so their token
maps are built per device from those slots. Climate and fan presets have static maps; the vendor `off` maps to
`system_off` or `stopped`, and `heat_cool` maps to `auto`. A thermostat that offers `heat_cool` and no `auto` is
sent `heat_cool` for the automatic mode.

Every command topic passes `AllowedCommandTopics` when its config is read; a refused topic builds no route, so
nothing can be sent to it. Each publish checks its topics against the same policy once more and publishes
nothing if one fails. The patterns are matched by an automaton run over the topic, in time proportional to the
topic length times the pattern length, with no backtracking. The README gives the pattern syntax.

Each route records the component that registered it. When a component is registered again, re-keyed or removed,
its own routes are dropped first. Where two components of a device register the same command key, the later one
holds it; once that one drops it, an earlier component's route for the key takes its place again. A config that
is skipped or fails to parse changes nothing, so the component keeps its earlier registration, routes included.

A raw command, a vendor payload handed over as is, must be one JSON object that names no key twice, compared
regardless of case; anything else is refused as a bad `payloadJson` argument that says what is wrong, by a follower
before it forwards the command, and nothing is published. Each of its keys must name one of the device's command
routes and is published to that route's topic through the route's template; a JSON light takes its light keys as
one JSON command.

## Reported keys

Each message names the numeric capabilities it wrote (`CanonicalDevice.ReportedKeys`), mapped to canonical keys
through the component's state key. A retained delivery names none, since a reconnect or lease handover replays
stored messages in bulk.

Readings are stamped with their receipt time. A message still in flight on a closed connection is dropped, and a
replica that has lost the lease does not report it.
