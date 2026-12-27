# UniFi Protect internals

Configuration, the device tables and troubleshooting are in the
[plugin README](../../src/Reeve.Plugins.UniFiProtect/README.md).

## Protocol

The plugin speaks only the console's official integration API, as the vendor's OpenAPI document describes it. It
does not use the private Protect API, and it ships no third-party library: the client is `HttpClient`,
`ClientWebSocket` and `System.Text.Json`.

Every request goes to `<ControllerUrl>/proxy/protect/integration/v1` with the key in `X-API-KEY`:

| Call | Use |
|---|---|
| `GET /meta/info` | checks the key and reads the Protect version |
| `GET /cameras`, `/lights`, `/sensors` | the devices and their state |
| `PATCH /cameras/{id}`, `/lights/{id}` | a command |
| `GET /cameras/{id}/rtsps-stream` | the stream addresses, asked each time the media plane needs one |
| `GET /cameras/{id}/snapshot` | named to the host as the camera's snapshot origin, with the key as a header |
| WebSocket `/subscribe/devices` | devices added, changed and removed |
| WebSocket `/subscribe/events` | motion, smart detections, rings |

REST calls use the host's egress client, so the host list and the certificate pin apply. The WebSockets are opened
by the plugin itself and validate the certificate against the same pin, or against the host's trusted roots when no
pin is set.

## Connection model

A session opens both WebSockets first, then lists the devices over REST, then applies what the streams delivered in
the meantime, so no change between the listing and the subscription is lost. Everything that changes state runs on
one reader: stream messages, the two-second motion tick and resyncs pass through one queue.

A device update on the stream is partial. It is merged into the stored device member by member, nested objects
included, and the device is projected again from the merged state. An update may name several ids at once. A device
is declared again when its name or the set of capabilities it advertises changes.

An event update is partial too: after the first message, the console sends only the event id and the members that
changed. The plugin keeps every open camera event by id. An object or sound type is reported once per event, and an
event that arrives already ended is still reported. Ended event ids are remembered (the last 256), because the
console repeats the closing update. An event that is never ended is dropped after ten silent minutes, so a lost
closing message cannot hold a camera in motion.

The source time of an event is the console's `start` time. The source time of a state is the time of receipt; only
the replica that holds the lease receives the streams.

## Replicas

The WebSocket session belongs to one replica. It takes the connection-ownership lease `unifi-protect:<instance id>`
before it connects, probes it every 15 s and closes the session when the lease is lost, without marking a device
offline. A replica without the lease retries every 10 to 15 s and reports Healthy.

Commands and media questions need no session: any replica writes a command with one `PATCH` and reads the stream
address with one `GET`. The state change comes back on the holder's stream. A resync on a replica without the lease
is forwarded to the holder.

## Commands

A command is turned into one `PATCH` body before anything is sent, so a command with a value the plugin cannot
carry is refused whole. Only canonical commands are accepted. A source id that is not `camera-`, `light-` or
`sensor-` followed by letters, digits and dashes is refused, so a command can address nothing else on the console.

## Failure handling

When the session fails while the replica holds the lease, every device is published offline, health turns Degraded
with the reason, and the session is opened again after 10 to 15 s. The new session lists the devices again and
publishes them. A device that the console no longer lists after a reconnect is reported unavailable; a device the
console removes while connected is removed in Reeve.

A response of more than 8 MiB or a stream message of more than 1 MiB ends the session. A stream message that is not
a JSON object is skipped.

## Testing

`tests/Reeve.Plugins.UniFiProtect.Simulator` is a stand-in console written from the vendor's OpenAPI document: the
REST endpoints, both WebSocket streams, key checking and a self-signed certificate. It shares no code with the
plugin. Its seed devices validate against the OpenAPI schemas. The end-to-end tests load the plugin through the
SDK's `PluginHarness` and drive it against the simulator. Run alone (`dotnet run --project
tests/Reeve.Plugins.UniFiProtect.Simulator -- <port> <api key>`), the simulator also serves another client, and
its `/sim` endpoints push device changes and events.

No real console was available when the plugin was written. What the simulator cannot show is listed in the README's
limits: how a real console fills partial updates, and whether the media plane and the backend accept the console's
certificate.
