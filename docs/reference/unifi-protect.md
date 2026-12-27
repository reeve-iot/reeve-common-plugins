# UniFi Protect internals

Configuration, the device tables and troubleshooting are in the
[plugin README](../../src/Reeve.Plugins.UniFiProtect/README.md).

## Protocol

The plugin speaks only the console's official integration API, as the vendor's OpenAPI document describes it. It
does not use the private Protect API, and it ships no third-party library: the client is `HttpClient`,
`ClientWebSocket` and `System.Text.Json`. The document does not say when a sensor's reading counts, nor that the
console sends partial and already ended event updates; those rules come from
[uiprotect](https://github.com/uilibs/uiprotect), and the light behaviour from Home Assistant's integration. See
[third-party code](../../CONTRIBUTING.md#third-party-code).

Every request goes to `<ControllerUrl>/proxy/protect/integration/v1` with the key in `X-API-KEY`:

| Call | Use |
|---|---|
| `GET /meta/info` | checks the key and reads the Protect version |
| `GET /cameras`, `/lights`, `/sensors` | the devices and their state |
| `GET /lights/{id}` | the light's settings, read before a brightness command |
| `PATCH /cameras/{id}`, `/lights/{id}` | a command |
| `GET /cameras/{id}/rtsps-stream` | the stream addresses, asked each time the media plane needs one |
| `GET /cameras/{id}/snapshot` | named to the host as the camera's snapshot origin, with the key as a header |
| WebSocket `/subscribe/devices` | devices added, changed and removed |
| WebSocket `/subscribe/events` | motion, smart detections, rings |

REST calls use the host's egress client, so the host list and the certificate pin apply. The WebSockets are opened
by the plugin itself and validate the certificate against the same pin, or against the host's trusted roots when no
pin is set. They follow no redirect, because a redirect would carry the API key to another address.

## Connection model

A session opens both WebSockets first, then lists the devices over REST, then applies what the streams delivered in
the meantime, so no change between the listing and the subscription is lost. Everything that changes state runs on
one reader: stream messages, the two-second motion tick and resyncs pass through one queue.

A device update on the stream is partial. It is merged into the stored device member by member, nested objects
included, and the device is projected again from the merged state. An update may name several ids at once. A device
is declared again when its name or the set of capabilities it advertises changes.

After the first message, a console sends only the event id and the members that changed, as uiprotect's sources
show. The OpenAPI document describes an update as the whole event, and the plugin understands both. The plugin keeps
every open camera event by id. An object or sound type is reported once per event, and a detection, sound or ring
that arrives already ended is still reported; a motion that arrives already ended is not, because it is a state and
there is nothing left to show. Ended event ids are remembered (the last 256), because the console repeats the closing
update. An event that is never ended is dropped after ten silent minutes, so a lost closing message cannot hold a
camera in motion. A resync keeps the open events. A lost connection ends every motion, because nothing reports its
end, and keeps the other events, so a ring or a detection is not reported twice.

The source time of an event is the console's `start` time. The source time of a state is the time of receipt; only
the replica that holds the lease receives the streams.

## Replicas

The WebSocket session belongs to one replica. It takes the connection-ownership lease `unifi-protect:<instance id>`
before it connects, probes it every 15 s and closes the session when the lease is lost, without marking a device
offline. The lease is kept while the session reconnects. A replica without the lease, or one that could not ask for
it, retries every 10 to 15 s and reports Healthy.

Commands and media questions need no session: any replica writes a command with one `PATCH` and reads the stream
address with one `GET`. The state change comes back on the holder's stream. A resync on a replica without the lease
is forwarded to the holder. A resync without a connection to the console, or whose connection ends before it is done,
fails with the reason. Reeve's resync endpoint does not pass that reason on: the operator sees a general server error,
and finds the reason in the instance's health and in the backend's log.

## Commands

A command is turned into one `PATCH` body before anything is sent, so a command with a value the plugin cannot
carry is refused whole. Only canonical commands are accepted. A source id that is not `camera-`, `light-` or
`sensor-` followed by letters, digits and dashes is refused, so a command can address nothing else on the console.
A command fails as a timeout, because the console may have carried it out, when its answer does not arrive within 10 s,
is cut off, is a gateway error (502, 504), or is a success status without the changed device, which the OpenAPI document
promises as the answer.

A brightness command first reads the light and sends its whole `lightDeviceSettings` back with the new level, as Home
Assistant does, because the document does not say whether the console merges a partial object or replaces it. The
commands for one light run one after another on a replica, so the last one given is the one the light ends with. While
the console is silent the waits add up: of three brightness commands given at once, the last fails after about 30 s.
Two replicas do not wait for each other. When both command the same light at once, the light can end with the state or
level of the earlier command; each command still reports truthfully whether it was carried out, and the console's next
update shows the real state. A change made to the same settings in Protect between the read and the write is undone.
The status light of a camera is sent as `ledSettings.isEnabled` alone, also as Home Assistant does.

## Failure handling

When the session fails while the replica holds the lease, every device is reported unavailable, health turns Degraded
with the reason, and the session is opened again after 10 to 15 s. Apart from ending a
motion that was going on, no state is published again, so a replica that gets the lease back does not store old
values. The new session lists the devices again and
publishes them. A device that the console no longer lists after a reconnect is reported unavailable; a device the
console removes while connected is removed in Reeve.

The host reads any state report as a sign that the device is online, so a device already reported unavailable gets no
state report until the console calls it connected again; a new name or setting shows then too. Rings and detections of
such a camera are still reported, because the console sends device changes and events over two separate streams and an
event can arrive first. Only its motion is held back.

What happens while there is no connection is lost: the API has no call for past events, so a ring or a detection during
an outage is never reported.

A response of more than 8 MiB or a stream message of more than 1 MiB ends the session. A stream message that is not
a JSON object is skipped.

## Testing

`tests/Reeve.Plugins.UniFiProtect.Simulator` is a stand-in console written from the vendor's OpenAPI document: the
REST endpoints, both WebSocket streams with whole or partial event updates, key checking and a self-signed
certificate. It shares no code with the plugin. Its seed devices validate against the OpenAPI schemas. The end-to-end
tests load the plugin through the SDK's `PluginHarness` and drive it against the simulator. Run alone (`dotnet run
--project tests/Reeve.Plugins.UniFiProtect.Simulator -- <port> <api key>`), the simulator also serves another client,
and its `/sim` endpoints push device changes and events.

No real console was available when the plugin was written, so how a real console fills its updates is not shown.
