# DLNA / UPnP AV internals

Configuration, capabilities and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.DLNA/README.md).

## Connection model

Each renderer of an instance is polled by one replica only: the one holding that instance's connection-ownership lease
for the renderer, whose resource id is the renderer's UDN. A replica refused the lease retries every 10–15 s until it
wins it, static renderers included. The holder probes the lease every 30 s; a lost lease, or a probe that throws or
does not answer within 3 s, stops the poll loop, releases the lease and puts the renderer back on the retry schedule.
The holder also probes the lease before it reports a renderer online or offline, and leaves the report to the new
holder when the lease is lost. On a single-replica host the plugin always polls.

Discovery runs on every replica every `ScanIntervalMinutes`: the SSDP search (in `Both`), with a 3 s listening
window, and a fetch of each static URL whose renderer this replica does not poll or cannot reach. A renderer that the
search found under another address keeps that address. Answering renderers are resolved, each with its description and, when RenderingControl exists, its SCPD. A
renderer found again with a different description (control URLs, SCPD URL or `friendlyName`), for example after its
address changed, has its poll loop and lease replaced by new ones. A description fetch that fails skips only that
renderer; the scan loop keeps running.

A renderer that has not answered a poll for 24 hours is dropped at the start of the next discovery round: its poll
loop stops and its lease is released, so a replica that is waiting for the lease takes it and drops the renderer
in turn after 24 hours. A later round that finds the renderer connects it again.

Polls of one renderer run one at a time. Releasing a renderer cancels the running poll and waits for it before the
lease goes, so nothing is published for it afterwards.

While a renderer is not online, on its first poll and after every failed one, the plugin fetches its description
again before a poll or a command and compares the UDN. For an online renderer it does so before a command when the
last check is 30 s old or older, and not on every poll. So a device that takes over an address between two polls and
answers at the same control URL can be shown as the old one until a command or a failed poll, and can get its commands
for up to 30 s.

Resync polls each renderer this replica holds once, one after another. The holders keep their renderers current
by polling.

The plugin does not retry a command the host forwarded to the lease holder.

## Protocol

The device description is parsed in the `urn:schemas-upnp-org:device-1-0` namespace. The plugin takes the first
`device` whose type contains `MediaRenderer`, or the first device. Control and SCPD URLs are resolved against the
description URL. The RenderingControl SCPD gives the `Volume` state variable's `maximum`. When the
SCPD gets no answer, the volume is left empty and volume commands are refused until a later poll or command reads it.

Each poll sends `GetTransportInfo` and `GetPositionInfo` (`InstanceID` 0) and, with RenderingControl, `GetVolume`
and `GetMute`. Every action is a SOAP 1.1 POST with a `SOAPACTION` header; a non-success HTTP status, a SOAP fault
included, fails the action. `Play` is sent with `Speed` 1 and `Seek` with unit `REL_TIME`.

`RelTime` and `TrackDuration` are read as `H:MM:SS[.fff]`; `NOT_IMPLEMENTED` or a malformed value leaves the
field empty. `TrackMetaData` is parsed as DIDL-Lite as it arrives, and entity-decoded first only when that fails,
for renderers that double-encode it.

## Failure handling

The device is declared, with its capability descriptor, on the first successful poll; volume and mute are declared
only when RenderingControl exists.

A failed poll marks the renderer offline, also when no poll has succeeded yet. Further failures of an offline renderer
are logged at debug level. A lease that cannot be released is logged, the teardown goes on, and the lease expires by
itself.
