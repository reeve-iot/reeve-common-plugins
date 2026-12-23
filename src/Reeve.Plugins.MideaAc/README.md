# Midea Air Conditioner

Controls an air conditioner that speaks the Midea LAN protocol, directly over your network and without the vendor
app. The vendor cloud is used only to fetch the unit's local credentials, never in the control path. The unit
appears in Reeve as a climate device.

One instance controls one air conditioner. Most Midea air conditioners and their OEM rebrands (units whose vendor
app is NetHome Plus) use this protocol.

## Requirements

- A Reeve host with Reeve SDK 1.14.1 support.
- An air conditioner on Midea LAN protocol V3 (token and key). Discovery refuses units on the older protocol and
  other Midea appliances, such as dehumidifiers, with a message naming what it found.
- TCP port 6444 on the unit reachable from the Reeve backend, and UDP port 6445 unless you set `DeviceId`.
- For automatic credentials: outbound HTTPS from Reeve to `mapp.appsmb.com`.

## Installation

Install **Midea Air Conditioner** from the plugin marketplace in Reeve, where the official index lists it, then add
an instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/midea-ac`.

Give the unit a fixed address (a DHCP reservation, for example). The plugin connects to the address you configure,
and its id discovery is a unicast UDP probe to that address, because broadcast does not cross a routed network
boundary.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `DeviceIp` | Text | yes | | The unit's IPv4 or IPv6 address, for example `192.168.1.40`. IPv4 octets must not be zero-padded. |
| `PollIntervalSeconds` | Integer | no | `60` | How often the unit is read. The minimum is 30; a lower value is raised to 30 with a warning. |
| `MideaAccount` | Text | no | | Your own NetHome Plus account. Used only together with `MideaPassword`; otherwise the built-in service account for `MideaRegion` is used. |
| `MideaPassword` | Password | no | | Password for `MideaAccount`. Stored encrypted. |
| `MideaRegion` | Text | no | `DE` | Which built-in service account to use: `DE` (Europe), `KR` or `US`. Not used with your own account. Another value is not a configuration error; the credential fetch fails with a message listing the regions. |
| `DeviceId` | Text | no | | The unit's numeric id. Text because real ids exceed a 32-bit integer. Without it the plugin discovers the id over UDP. |
| `Token` | Password | no | | 128 hex characters. Set together with `Key` to skip the cloud entirely. Stored encrypted. |
| `Key` | Password | no | | 64 hex characters. Set together with `Token`. Stored encrypted. |
| `Port` | Integer | no | `6444` | TCP port, 1 to 65535. Change it only behind NAT. |

An invalid value (a malformed address, a port out of range, a non-integer `PollIntervalSeconds`, a token or key of
the wrong length or not hex, a zero or non-numeric `DeviceId`, or only one of `Token` and `Key`) leaves the instance
NotConfigured with a message naming the field.

There is no name field. A new unit appears as `AC - <first 8 characters of the instance id>`; rename it on the device
like any other.

### Credentials

By default you enter no credentials. The plugin discovers the device id over UDP, fetches a token and key from the
NetHome Plus cloud, checks them against the unit, stores them encrypted in the plugin's object storage, and uses
them from then on without contacting the cloud again.

The plugin fetches new credentials only when the unit itself rejects the handshake. A timeout, a dropped connection
or a corrupt frame never triggers a fetch. Each replica makes at most one fetch attempt per hour, counted from the
attempt, so the vendor's shared credential API is not flooded; the limit is kept in memory and a restart clears it.
A discovery probe is a single UDP datagram and is not limited: every reconnect attempt, on its own backoff, probes
again until the unit answers, so a unit that was unreachable when the instance started is found within about two
minutes of answering. The discovered id is kept while the instance runs, and setting `DeviceId` skips the probe.

The built-in service accounts are public mailboxes shared by every client that uses them. If someone changes their
password, automatic fetching stops working for everyone; enter your own NetHome Plus account in that case.

To keep the cloud out entirely (no internet access, or credentials you already have), set `Token` and `Key`. The
plugin never refreshes, overwrites or repairs credentials you enter: if the unit rejects them, it keeps failing
until you change them or clear both fields.

## Permissions

| Permission | Required | Why |
|---|---|---|
| `storage` | yes | Keeps the fetched token and key, encrypted, so they survive restarts. |
| `http.outbound` | no | Fetches credentials from `mapp.appsmb.com`. Not needed when you enter `Token` and `Key`. |

Without `http.outbound` and without manual credentials, the connection attempt fails with a message naming the
permission.

## Devices and capabilities

The instance creates one climate device, source id `midea-ac:<instance id>`. Its features are read from the unit's
capability reply on every connection, so the device shows only what the unit reports.

| Key | Controllable | Values |
|---|---|---|
| `climate.mode` | yes | `system_off` plus the modes the unit supports among `auto`, `cool`, `dry`, `heat`, `fan_only`. `system_off` turns the unit off; there is no separate power switch. |
| `climate.targetTemperature` | yes | Range from the unit, or 16 to 30 °C when it reports none, in 0.5 °C steps. |
| `climate.currentTemperature` | no | Indoor temperature. |
| `climate.fanMode` | yes | The supported subset of `auto`, `low`, `medium`, `high`, plus `turbo` when the unit has it. |
| `climate.swingMode` | yes | `off`, `on`; only when the unit has vertical swing. |
| `climate.swingHorizontalMode` | yes | `off`, `on`; only when the unit has horizontal swing. |
| `climate.preset` | yes | `manual`, `eco`; only when the unit has ECO. |

Read-only vendor properties:

| Key | Meaning |
|---|---|
| `midea.outdoorTemperature` | Outdoor unit temperature, °C. |
| `midea.errorCode` | 0 means no fault; other codes are vendor-specific. |
| `midea.displayOn` | Whether the indoor unit's display is on. |
| `midea.freezeProtection` | Freeze protection; only when supported. |
| `midea.turbo` | Turbo state; only when supported. Set turbo through `climate.fanMode`. |

Changing the target temperature or the fan speed of a unit that is off turns it on, because the unit would otherwise
store the change and stay off. The mode is picked from the reading: heat when the target is more than 0.5 °C above
the room temperature, cool when it is more than 0.5 °C below, otherwise the unit's remembered mode. A mode the unit
does not support is never chosen. A mode in the same command always wins, off included. Swing and preset changes
never start the unit.

Reeve refuses a command for a feature the device does not declare. A command that arrives while the connection is
down (starting up, or reconnecting after a failure) fails without being sent.

## Health

| State | When |
|---|---|
| NotConfigured | The configuration is invalid; the message names the field. |
| Unknown | The instance has not started. |
| Healthy | The unit answers. With the message `follower — another replica holds the device connection`: this replica does not hold the connection, which is also the case while it waits between attempts after a failure (see below). |
| Degraded | A connection attempt is running and no read has succeeded yet, or the last successful read is more than three poll intervals old. The message gives the reason. |

After a failed attempt the plugin releases the device connection and waits before the next one: a random wait below
a ceiling that doubles from 2 seconds to 2 minutes, or 5 minutes after a failed credential renewal. During that wait
health reads Healthy with the `follower` message, even on a single replica, and the device is reported unavailable.
The reason is always in the backend log, as a warning `The air conditioner connection dropped (attempt N); retrying
in …` with the error, or as an error after a rejected handshake or a failed renewal.

## Limits

- Air conditioners on protocol V3 only; one unit per instance.
- Polling is limited to once every 30 seconds.
- The vendor properties are read-only; the plugin takes typed climate commands only.
- With several replicas, automatic credentials need object storage shared by all of them. With a filesystem
  provider that is local to each replica, each replica stores and fetches its own pair.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| The unit drops off Wi-Fi and comes back only after a power cycle | It was polled too often. Keep `PollIntervalSeconds` at 30 or more, and make sure no other client polls it as well. |
| The unit disappears from the network after about a day | Midea Wi-Fi modules need outbound internet access even though control is local. Do not block the unit's own internet access. |
| The device is unavailable and health reads Healthy `follower` on a single replica | The plugin is waiting after a failed attempt. Read the reason in the backend log, or in the Degraded message while an attempt runs, and use the rows below. |
| Discovery failed | The unit did not answer on UDP 6445, often because it is switched off at the wall or the port is filtered. Every reconnect attempt probes again, so the plugin recovers by itself once the unit answers; set `DeviceId` to skip the probe. |
| `The previous credential acquisition attempt was … min ago` | A fetch was attempted less than an hour ago on this replica and failed, or the unit rejected the fetched credentials. The reason of the failed fetch is in the earlier backend log line (`… (attempt 1) …`). Fix that cause (rows below), then wait for the time the message names, restart the instance, or enter `Token` and `Key`. |
| A cloud login error while using the built-in account | Enter your own NetHome Plus account in `MideaAccount` and `MideaPassword`. |
| `The device rejected the credentials entered manually` | Correct `Token` and `Key`, or clear both to let the plugin fetch them. |
| Degraded with the age of the last read | The unit stopped answering on a connection that had worked. Check that it is powered and reachable on TCP 6444. |

## Licence and attribution

The protocol layer is written in C#. The appliance semantics and the cloud client are ported from
[msmart-ng](https://github.com/mill1000/midea-msmart) (MIT); its licence ships in the plugin's
`THIRD-PARTY-NOTICES.md`. homebridge-midea-platform, hubitat_midea and openHAB's mideaac binding were used as
behavioural references.

## How it works

See the [reference page](../../docs/reference/midea-ac.md).
