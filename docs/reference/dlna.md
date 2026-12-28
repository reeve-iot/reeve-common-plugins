# DLNA / UPnP AV internals

Configuration, capabilities and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.DLNA/README.md).

## Connection model

Each renderer of an instance is polled by one replica only: the one holding that instance's connection-ownership lease
for the renderer, whose resource id is the renderer's UDN. A replica refused the lease retries every 10–15 s until it
wins it, static renderers included. The holder probes the lease every 30 s; a lost lease, or a probe that throws,
stops the poll loop, releases the lease and puts the renderer back on the retry schedule. The holder also probes the
lease before it reports a renderer online or offline, and leaves the report to the new holder when the lease is lost.
A probe without an answer after 3 s releases nothing: the report waits for the next poll, the release for the next
probe. On a single-replica host the plugin always polls.

Discovery runs on every replica every `ScanIntervalMinutes`: the SSDP search (in `Both`), with a 3 s listening window,
and a fetch of each static URL, except one from which this replica polls a renderer it reaches. A static URL that
leads to a renderer this replica reaches at another address changes nothing; one that leads to an offline renderer
moves it there. Answering renderers are resolved, each with its description and, when RenderingControl exists, its
SCPD. A renderer found again with different control URLs, SCPD URL or `friendlyName`, for example after its address
changed, has its poll loop and lease replaced by new ones; a different description URL alone changes nothing. A
description fetch that fails skips only that renderer; the scan loop keeps running.

A renderer that has not answered a poll for 24 hours is dropped at the start of the next discovery round: its poll
loop stops and its lease is released, so a replica that is waiting for the lease takes it and drops the renderer
in turn after 24 hours. A later round that finds the renderer connects it again.

Polls of one renderer run one at a time. Releasing a renderer cancels the running poll and waits for it before the
lease goes, so nothing is published for it afterwards.

The plugin compares the UDN in the description at the renderer's address before a poll while the renderer is not
online, before a poll when it last did so `ScanIntervalMinutes` ago, and before a command when the last match is 30 s
old or older or the renderer is not online. A different UDN marks the renderer offline and refuses the command. A
description that does not answer within 3 s, or has no readable UDN, does neither, and does not count as a match. So a
device that takes over an address between two polls and answers at the same control URL can be shown as the old one
for up to `ScanIntervalMinutes`, and can get its commands for up to 30 s.

Resync polls each renderer this replica holds once, one after another. The holders keep their renderers current
by polling.

The plugin does not retry a command the host forwarded to the lease holder.

## Protocol

The device description is parsed in the `urn:schemas-upnp-org:device-1-0` namespace. The plugin takes the first
`device` whose type contains `MediaRenderer`, or the first device. Control and SCPD URLs are resolved against the
description URL. The RenderingControl SCPD gives the `Volume` state variable's `maximum`. When the SCPD does not
answer within 3 s or answers with a server error, the volume is left empty and volume commands are refused until a
later poll or command reads it. After three such reads the maximum is taken as 100, and the SCPD is read again by
every poll for five minutes, then every `ScanIntervalMinutes`. Commands and polls that need it at the same time share
one read.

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
