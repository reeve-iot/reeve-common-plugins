# DLNA / UPnP AV internals

Configuration, capabilities and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.DLNA/README.md).

## Connection model

Each renderer of an instance is polled by one replica only: the one holding that instance's
connection-ownership lease for the renderer, whose resource id is the renderer's UDN. A replica refused the
lease retries every 10–15 s until it wins it, static renderers included. The holder probes the lease every 30 s;
a lost lease, or a probe that throws, stops the poll loop, releases the lease and puts the renderer
back on the retry schedule. On a single-replica host the plugin always polls.

Discovery runs on every replica: the SSDP search (in `Both`) every `ScanIntervalMinutes`, with a 3 s listening
window. Answering renderers are resolved, each with its description and, when RenderingControl exists, its SCPD. A
renderer found again with a different description (control URLs, SCPD URL or `friendlyName`), for example after its
address changed, has its poll loop and lease replaced by new ones. A description fetch that fails skips only that
renderer; the scan loop keeps running.

Resync polls each renderer this replica holds once, one after another. The holders keep their renderers current
by polling.

The plugin does not retry a command the host forwarded to the lease holder.

## Protocol

The device description is parsed in the `urn:schemas-upnp-org:device-1-0` namespace. The plugin takes the first
`device` whose type contains `MediaRenderer`, or the first device. Control and SCPD URLs are resolved against the
description URL. The RenderingControl SCPD gives the `Volume` state variable's `maximum`.

Each poll sends `GetTransportInfo` and `GetPositionInfo` (`InstanceID` 0) and, with RenderingControl, `GetVolume`
and `GetMute`. Every action is a SOAP 1.1 POST with a `SOAPACTION` header; a non-success HTTP status, a SOAP fault
included, fails the action. `Play` is sent with `Speed` 1 and `Seek` with unit `REL_TIME`.

`RelTime` and `TrackDuration` are read as `H:MM:SS[.fff]`; `NOT_IMPLEMENTED` or a malformed value leaves the
field empty. `TrackMetaData` is parsed as DIDL-Lite as it arrives, and entity-decoded first only when that fails,
for renderers that double-encode it.

## Failure handling

The device is declared, with its capability descriptor, on the first successful poll; volume and mute are declared
only when RenderingControl exists.
