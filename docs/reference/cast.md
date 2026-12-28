# Google Cast internals

Configuration, capabilities and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.Cast/README.md).

## Connection model

Each device of an instance has one connection, opened only by the replica holding that instance's
connection-ownership lease for the device; the lease's resource id is the device's source id. The lease is
acquired before the socket is opened. A replica that is refused the lease retries every 10–15 s until it wins
it, static devices included. On a single-replica host the plugin always connects.

The holder probes the lease every 30 s. A lost lease, or a probe that throws, closes the connection, releases the
lease and puts the device back on the retry schedule. The holder also probes the lease before it reports a device
online or offline, and leaves the report to the new holder when the lease is lost. A probe without an answer after 3 s
releases nothing; a report that waited for it, failed, or got no answer from the host within 5 s is made again at the
next 30 s mark that finds the lease held.

mDNS browsing runs on every replica at `MdnsScanIntervalMinutes`. When a known device is reported at a new host
or port, the old connection is closed, its lease released, and the device dialled at the new address.

A dropped connection reconnects on the same lease, starting after about 1.25 s and doubling up to 37.5 s
(the 30 s base plus 25 %). The device is marked online after the TLS handshake, device authentication and the
initial `CONNECT` and `GET_STATUS`. It is marked offline once per connection when it is torn down: by the receive loop on end of stream, an
oversized frame or a read error, or by the heartbeat after three silent intervals or a failed PING.

Resync asks each connection this replica holds for its receiver status. The holders keep their devices current
from the status messages the receivers push.

The plugin does not retry a command the host forwarded to the lease holder.

## Protocol

CASTV2 over TLS: each frame is a 4-byte big-endian length followed by a protobuf `CastMessage`. Everything the peer
sends is treated as untrusted: a frame longer than 1 MiB drops the socket, and a frame that does not parse is
skipped.

The TLS handshake accepts the device's self-signed certificate; device authentication then requires it to be
current and to expire within 4 days, as Chrome does. After the handshake the plugin sends a binary `DeviceAuthMessage` on
`urn:x-cast:com.google.cast.tp.deviceauth` with a 16-byte random nonce, SHA-256 and RSASSA-PKCS1-v1_5. The answer's
device certificate must chain through its intermediates to the Cast Root CA or the Eureka Root CA embedded in the
plugin, and its signature, PKCS1 or PSS over SHA-1 or SHA-256 as the answer states, must verify over the echoed
nonce followed by the DER of the TLS certificate the device presented. An answer that echoes no nonce is verified
over the certificate alone, as older devices sign it; one that echoes a different nonce is rejected. Without
`AllowUnverifiedDevices`, the plugin reads frames until the answer arrives, within the connect timeout, sends nothing
else meanwhile, and closes the connection on any failure; a command for the device fails as not connected until it
passes. With it, the plugin goes on at once, checks the answer when the receive loop reads it, and warns if none
arrives within the connect timeout.

The device certificate and its key are the device's own, so the SHA-256 of that public key identifies the device. For
a device found by mDNS the plugin keeps it in memory per device id from the first verified connection. On every later
connection it compares the key before anything but the challenge is sent, and closes the connection to a device that
proves another key. When mDNS reports the id at another address, or a refused one at the same address, the next
connection learns its key anew, so a speaker group follows its leader. A device that proves no key is refused or, with
`AllowUnverifiedDevices`, accepted, and is not compared. Neither is a device of `StaticDevices`, whose id is its
address.

On connect the plugin sends `CONNECT` and `GET_STATUS` to `receiver-0`. When a receiver status names a running
app with a new transport id, it sends `CONNECT` and a media `GET_STATUS` to that transport. The running app is the
first entry in `applications` not marked `isIdleScreen`, so an idle device reads as `standby` and the media
channel never binds to the screensaver.

A launch by display name or by app id in any letter case sends the app id exactly as the device reported it.

## State mapping

Vendor player states map as `PLAYING` → `playing`, `PAUSED` → `paused`, `BUFFERING` → `buffering`, `IDLE` → `idle`;
any other value → `on`. Volume level 0–1 becomes 0–100 rounded half away from zero; a volume command is clamped to
0–100.

The first status declares the device. Each time the list of launchable apps grows, the full capability descriptor is
declared again. A repeated identical status declares nothing.
