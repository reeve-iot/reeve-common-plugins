# NUT UPS

Reads a UPS that [Network UPS Tools](https://networkupstools.org/) monitors, through its `upsd` server over
the native NUT TCP protocol, and publishes it in Reeve as a sensor device: power, voltage, current and
battery, plus the UPS status, runtime, input voltage, apparent power and load. A UPS often carries loads
that cannot sit behind a smart plug, and this lets its consumption be tracked like a metering plug's.

The plugin is read-only. One instance reads one UPS and creates one device; two UPSes on one server are two
instances.

## Requirements

- A NUT `upsd` server that accepts TCP connections from every Reeve backend replica, since any replica may
  become the one that connects. By default `upsd` listens on localhost only: add a `LISTEN` line for an address
  the backend can reach in `upsd.conf`, and open the port (3493 by default) in any firewall in between.
- No NUT account. Reading variables needs no `upsd.users` entry, and the plugin never logs in.
- A Reeve host with Reeve SDK 1.13.0 support.

## Installation

Install **NUT UPS** from the plugin marketplace in Reeve, where the official index lists it, then add an
instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/nut`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `host` | Text | yes | | `upsd` host name, IPv4 address or IPv6 address. An IPv6 address may be bracketed (`[::1]`) or not. |
| `port` | Integer | no | `3493` | `upsd` TCP port, 1–65535 |
| `upsName` | Text | yes | | The UPS name as `LIST UPS` returns it: the `<ups>` in `upsc <ups>@<host>`. ASCII without whitespace, control characters, `"` or `\`. |
| `pollIntervalSeconds` | Integer | no | `10` | Poll period. A value below 2 is raised to 2 with a warning. |
| `nominalPowerWatts` | Integer | no | | Nominal real power from the nameplate, a positive integer. When set, it overrides the UPS's own `ups.realpower.nominal`. |

Invalid configuration makes the instance NotConfigured with a message naming the field; starting it never
fails. The host must be a host name or an IP address, without a scheme, path or `name:port`.

An IP address is parsed by .NET's `IPAddress.TryParse` rules:

- zero-padded (`192.168.001.005`) and hex (`0x7f.0.0.1`) IPv4 parts are accepted;
- a short IPv4 form (`127.1`, `192.168.1`, `3232235777`) is accepted with a warning naming the address it
  dials (127.0.0.1, 192.168.0.1, 192.168.1.1);
- `[v6]:port` is accepted, but the port inside it is ignored in favour of `port`, with a warning when the two
  differ;
- a zero-padded part whose octal value differs from its decimal one, such as `010.0.0.1` (which dials
  8.0.0.1), is refused.

## Permissions

None. The plugin opens a raw TCP connection, which is not subject to the host's outbound HTTP host list.

## Devices and capabilities

The device's `sourceId` is `<upsName>@<host>:<port>`, with `host` exactly as written in the configuration.
Its initial name is `UPS <upsName>`; rename it on the logical device like any other.

Each field is declared only when its source variable is present, and the device description is announced
again whenever that set changes, so a variable that appears later is declared before its first value.

| Field | Source | Notes |
|---|---|---|
| `power` (W) | `ups.realpower` | measured |
| `power` (W) | `ups.load` × nominal / 100 | only when `ups.realpower` is absent or not numeric; nominal is `nominalPowerWatts` when set, otherwise `ups.realpower.nominal` |
| `voltage` (V) | `output.voltage` | the voltage the load receives |
| `current` (A) | `output.current` | never derived from power and voltage |
| `battery_level` (%) | `battery.charge` | |
| `battery_low` | `LB` in `ups.status` | |
| `nut.status` (text) | `ups.status` | verbatim, e.g. `OL CHRG` |
| `nut.onBattery` (boolean) | `OB` in `ups.status` | |
| `nut.batteryRuntime` (s) | `battery.runtime` | |
| `nut.inputVoltage` (V) | `input.voltage` | |
| `nut.apparentPower` (VA) | `ups.power` | |
| `nut.load` (%) | `ups.load` | |
| `nut.powerEstimated` (boolean) | | true when `power` came from the load estimate; declared together with `power` |

The `nut.*` fields are read-only. A non-numeric, empty or negative value leaves its field without a value for
that reading, never zero: some drivers report `-1` for "unknown". An empty `ups.status` leaves `nut.status`,
`nut.onBattery` and `battery_low` without a value rather than false. `ups.power.nominal` (VA) is never used
for the power estimate, because VA × load is apparent power, not real power.

The device has no commands. For energy (kWh), build a utility meter on its power capability.

## Health

| State | When |
|---|---|
| Unknown | not started yet, starting, or waiting for the previous run's worker after a Stop that timed out |
| NotConfigured | invalid configuration, or `upsd` does not list `upsName` and has not listed it since Start; the message names the UPS it looked for and up to 10 names the server returned |
| Healthy | polling without errors; within the first 3 poll intervals after this replica took the connection, even when it cannot reach `upsd` yet; or another replica holds the UPS connection (`follower — another replica holds the UPS connection`) |
| Degraded | no successful poll for more than 3 poll intervals; `upsd` reports `DATA-STALE`, `DRIVER-NOT-CONNECTED` or `UNKNOWN-UPS`; `upsName` disappeared after it had been seen; or the UPS gives no power source |

## Limits

- No commands (`INSTCMD`, `SET VAR`), no login (`USERNAME` / `PASSWORD`) and no STARTTLS.
- Outlet groups (`outlet.N.*`) are not separate devices.
- No energy reading; use a utility meter on the power capability.
- A UPS feeding several machines reports their sum. Per-machine power needs a UPS or PDU per machine.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| NotConfigured: `upsd at … does not list a UPS named '…'` | `upsName` does not match a name from `LIST UPS`. Use one of the names the message lists; the plugin retries every 40–60 s. |
| The device stays offline and health says no successful poll | The backend cannot reach `upsd`. Check the `LISTEN` line in `upsd.conf` and the firewall. |
| Degraded: `upsd reports DATA-STALE …` or `DRIVER-NOT-CONNECTED` | The NUT driver has no fresh data from the UPS. Fix the driver on the NUT host; the device comes back online with the first good reading. |
| Degraded: `UPS reports no usable ups.realpower …; set nominalPowerWatts to estimate power from ups.load.` | The UPS reports neither real power nor a nominal power in watts. Set `nominalPowerWatts` from the nameplate. No power value is published until then, since 0 W would read as a real measurement; the other fields keep working. |
| Degraded: `… so power can be neither measured nor estimated.` | The UPS reports neither real power nor a load. Power cannot be tracked for this model. |
| NotConfigured because of the host | The host has a scheme, a path or `name:port`, or an IPv4 part with a leading zero that reads differently as octal. Write the address without leading zeros, or use a host name, and put the port in `port`. |
| Unknown: `Waiting for the previous run's worker to finish.` | A Stop did not finish within 10 s. The next Start waits for that worker before it polls, so two runs never share one connection; polling starts when it ends. If it never ends, restart the backend. |

## How it works

Connection handling, replicas and failure behaviour are described in the
[reference page](../../docs/reference/nut.md).
