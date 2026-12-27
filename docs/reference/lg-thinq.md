# LG ThinQ internals

Configuration, devices and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.LgThinQ/README.md).

## Connection model

Only the replica that holds the connection-ownership lease `lg-thinq-account` of the instance talks to LG. The others
retry the acquire every 45 s plus up to 45 s of jitter. The holder probes the lease every minute; when it is lost, the
holder closes the push connection without marking devices offline. A command or a resync on another replica is forwarded
to the holder and never retried.

The holder works in steps, one a minute, or at once after a resync, a command or a closed push connection. A step makes only
the calls that are due:

| Due | Calls |
|---|---|
| First step, then every `RefreshIntervalMinutes`, and on a resync | `GET /devices`; for an appliance that is new, and for all on a resync, `GET /devices/{id}/profile` and `GET /devices/energy/{id}/profile`; then `GET /devices/{id}/state` for each |
| A new appliance | `POST /push/{id}/subscribe` and `POST /event/{id}/subscribe` |
| Every 12 hours | `POST /event/{id}/subscribe` for each, because the plugin asks for subscriptions of 24 hours, the longest LG documents; after a failure again in an hour |
| 10 s after the last command of a burst | `GET /devices/{id}/state` of that appliance, unless LG has pushed the commanded values by then |
| Once per start | `GET /route`, `POST /client` and `POST /client/certificate` for the push connection |
| Once a day, for an appliance with an energy meter | three `GET /devices/energy/{id}/usage`; again after 6 hours when LG had no value for the day |

Five supported appliances cost about 6 calls an hour at the default interval. No call is made for an unsupported type.

When LG answers a call for one appliance with an error or not in time, that costs this appliance only: the call for it is tried
again after 15 minutes, doubling up to 1 hour, and at each refresh for its state, while the others are read and renewed on
schedule. The health is Degraded and names the appliance and the reason. LG as a whole counts as failed when it cannot be
reached or the device list fails.

An unexpected error, such as the device store of Reeve being down, ends the connection. It is started again after 1 min,
doubling up to 1 hour; the count starts over after a connection that lasted an hour.

An appliance that is missing from two device lists in a row is removed from Reeve.

## Requests

Requests go to `https://api-kic.lgthinq.com`, `api-aic` or `api-eic` by country, with the token as bearer and the headers
`x-country`, `x-message-id` (a random UUID in unpadded base64url), `x-client-id`, `x-api-key` and `x-service-phase: OP`.
The API key comes from the instance's configuration, a secret field without a default. LG documents one fixed value for
every caller ([LG ThinQ API](https://smartsolution.developer.lge.com/en/apiManage/thinq_connect)); the value is not in this
repository.

The client id is `reeve-` and a random UUID, created at the first start and stored with the instance's data protector
applied. When it cannot be decrypted the plugin stops instead of creating another, because LG's SDK warns that many
clients can get the calls blocked.

| LG's answer | What the plugin does |
|---|---|
| 1306, 1305, 1309 or HTTP 429 (call limit) | no call for an hour, commands included, Degraded; the push connection stays open |
| 1103, 1218, 1302 or HTTP 401 (token), 1301 (API key), 1303, 1304, 1307, 1310 (account, terms, country) | no call for an hour, commands included, Unhealthy, with a message for each |
| HTTP 403 without an LG code | the same, with a message that names the API key first and then the token. How LG really answers a wrong key was not observed |
| 1222, to a reading or a command | the appliance is offline until its state can be read again: after its next report, at most once a minute, or at the refresh |
| another code for one appliance | logged; the other appliances go on |
| no answer, or an unreadable one | Degraded; asked again after 1 min, doubling up to 1 hour |

LG's message text is not passed on; each known code has a text of the plugin's own.

## Push connection

LG pushes over MQTT 3.1.1 with TLS on the AWS IoT server that `/route` names. The plugin creates an RSA key, has LG sign a
certificate for it, and connects with that certificate and the client id. The key and the certificate exist in memory only:
they are requested at each start and never stored or logged. The session is persistent, so LG delivers what was published
during a short interruption. When the server no longer knows the session, every state is read again, at most once in 15
minutes.

A connection that lasted an hour is opened again at once when it closes. One that closed sooner, and one that could not be
opened, waits 1 min, doubling up to 30 min; the wait starts over only after a connection that lasted an hour. The
health says what is true now: Degraded while there is no connection, and Healthy once there is one, with the number of times
it was closed in the last hour. Only when three connections in a row were closed within an hour of opening is it Degraded
while connected, and names the likely cause, a second host with the same client id; that ends once a connection has lasted
an hour. After five refused attempts in a row a
certificate older than a day is dropped and a new one requested.

Nothing is released at LG when an instance stops. LG's SDK deletes the client and the subscriptions on every stop; for
five appliances that is 11 calls per stop. The plugin does not, because without the registered client the persistent session
is gone too, and with it what LG would have delivered after a restart; and a plugin cannot tell a restart from the deletion
of its instance, because the Reeve SDK has no call for the latter. Event
subscriptions run out on their own; the client and the push subscriptions stay registered.

| `pushType` | Effect |
|---|---|
| `DEVICE_STATUS` | `report` holds only what changed. It is laid over the last state: objects member by member, lists by their `locationName` or `unit`. A report without `error` clears the error |
| `DEVICE_PUSH` | a `raw` device event with the `pushCode` |

The message is read both bare, as Home Assistant's integration receives it, and inside `event` or `push`, as LG documents
it. The source time of a state is the time it was received; one replica holds the connection, so one time is passed.

## Commands

A command is translated completely before its first request, so a refused value sends nothing. Each request is a
`POST /devices/{id}/control` with `x-conditional-control: true`, which has LG check the state of the appliance first.
Requests of one command are 2 s apart. The state that Reeve shows comes only from LG: from its report, and from the reading
10 s after the command. A further command moves the reading, and a refresh in between waits for it, so that no state is read
before the appliance has settled. Until then the plugin remembers what LG accepted, only so that the next command starts from
it. Once LG has reported every commanded value, the reading is dropped. For a washer or dryer, and for the target temperature of an
air conditioner, the reading always follows, because LG reports those under other names than it takes them.

| Canonical key | Request |
|---|---|
| `climate.mode` | `operation.airConOperationMode` `POWER_OFF` for `system_off`; otherwise `POWER_ON` when the air conditioner is off, then `airConJobMode.currentJobMode` |
| `climate.targetTemperature` | `temperatureInUnits` with `coolTargetTemperature`, `heatTargetTemperature` or `autoTargetTemperature` by the mode, and `unit` `C`, rounded to the profile's step |
| `climate.fanMode` | `airFlow.windStrength`, or `windStrengthDetail` on an appliance without it |
| `climate.swingMode`, `climate.swingHorizontalMode` | `windDirection.rotateUpDown`, `rotateLeftRight` |
| `airpurifier.isOn`, `fanMode`, `presetMode` | `operation.airPurifierOperationMode`, `airFlow.windStrength`, `airPurifierJobMode.currentJobMode` |
| `humidifier.isOn`, `targetHumidity`, `mode` | `operation.dehumidifierOperationMode`, `humidity.targetHumidity`, `dehumidifierJobMode.currentJobMode` |
| `fan.*`, `light.*` of a hood | `ventilation.fanSpeed` and `lamp.lampBrightness`, always both, the other one as last known |
| `appliance.channels[n].targetTemperature` of a refrigerator | `temperatureInUnits` with the `locationName` and `targetTemperatureC`, rounded to the profile's step |
| `switch.channels[n].isOn` of a refrigerator | `refrigeration.expressMode` (1), `rapidFreeze` (2), `expressFridge` (3) |
| `appliance.command`, `appliance.isOn` | `operation.washerOperationMode` with the `location`, or `operation.dryerOperationMode` |

`POWER_OFF` answered with 2304, "not supported in power off", counts as done. `POWER_ON` answered with 2302, "not supported
in state", does not: a mode that follows in the same command is still sent, and otherwise the command is reported as
unconfirmed. LG's SDK takes both for success. A refusal whose meaning is known is reported as not carried out, or with the
number of parts LG accepted before. Anything else (no answer, 2209, 2000, HTTP 5xx, a code the plugin does not know) is a
timeout that says the outcome is not known. A value that the profile lists under `except` is refused; a hood takes the
nearest speed that is not.

## State mapping

| Canonical | Source |
|---|---|
| Climate mode | `system_off` when off; `COOL` and `ENERGY_SAVING` `cool`, `HEAT` `heat`, `AUTO` `auto`, `AIR_DRY` `dry`, `FAN` `fan_only`; any other job mode has no value |
| Target temperature | `targetTemperature` in Celsius while the mode is one with a setpoint; none while `twoSetEnabled` is on. The range is that of the present mode and is announced again when it changes |
| Fan mode | `LOW` `low`, `MID` `medium`, `HIGH` `high`, `AUTO` and `NATURE` `auto`; on an air conditioner `TURBO` and `POWER` `turbo`; others have no value |
| Air quality | `GOOD` `good`, `NORMAL` and `MODERATE` `moderate`, `BAD` and `UNHEALTHY` `poor`, `VERY_BAD` and `POOR` `very_poor` |
| Hood percentages | the level between the profile's minimum and maximum. Any percentage above 0 is at least the lowest speed. Switching on uses the lowest speed, and the brightest lamp |
| Operational state | `stopped`: `POWER_OFF`, `INITIAL`, `RESERVED`, `END`, `SLEEP`, `FROZEN_PREVENT_INITIAL`; `paused`: `PAUSE`, `FROZEN_PREVENT_PAUSE`, `RINSE_HOLD`; `error`: `ERROR`; every other known state `running`; an unknown state has no value, and the phase names it |
| Remaining time | `remainHour` and `remainMinute` in seconds; none when the appliance is off or the time is zero |
| Compartments of a refrigerator | channels 1 `FRIDGE`, 2 `FREEZER`, 3 `CONVERTIBLE`; `targetTemperatureC`, or `targetTemperatureF` converted while the `unit` is `F` |
| Door of a refrigerator | `doorStatus` at `MAIN`: `OPEN` open, `CLOSE` closed, anything else no value |
| Compartments of a kimchi refrigerator | channels 1 top, 2 middle, 3 bottom, 4 left, 5 right, 6 single; a number is a target temperature, a word a temperature level |

LG counts energy by the day of the user's own time zone, which the API does not tell. The plugin therefore asks for the
last day that has ended in every time zone: from 12:00 UTC on that is the day before, earlier the one before that. The
usage is a total of a past period and not a meter reading, so it is a vendor property and not `sensor.energy`.

## Differences from Home Assistant

The devices and values follow the `lg_thinq` integration, except that:

- the fan mode of an air conditioner comes from `windStrength`; Home Assistant prefers `windStrengthDetail`, whose
  steps in between Reeve has no words for;
- air cleaning and similar job modes have no climate mode, where Home Assistant shows fan only with a preset;
- the power of a washer or dryer is read from its run state, where Home Assistant shows its power switch as off;
- a command shows its result only once LG reports it, and `POWER_ON` answered with 2302 is no success;
- nothing is deleted at LG on a stop;
- the express functions of a refrigerator are the channels of one switch, and its fresh air filter mode is read-only;
- event subscriptions are requested for 24 hours and renewed every 12, where LG's SDK asks for 4464 hours.

## Verification

No LG account, token or appliance was used, and no request was sent to LG's API. The tests run the plugin against
`tests/Reeve.Plugins.LgThinQ.Simulator`, which shares no code with it. The simulator serves the HTTP API and checks its
headers, checks commands against the appliance's profile and state, issues the client certificate from the plugin's
signing request, and pushes over TLS and MQTT to a client that presents it.

It is loaded with the appliances of Home Assistant's own tests: three air conditioners, an air purifier, a dehumidifier, a
hood, a kimchi refrigerator, a washer and a WashTower dryer. Home Assistant has no recorded ordinary refrigerator, so that
one is constructed; see [below](#refrigerators). The expected values, ranges, modes and command payloads were
recorded from the unchanged `thinqconnect` 1.0.14 with the same files.

What this cannot show: whether LG accepts the client as a whole, its real call limit, how AWS IoT treats the persistent
session, the timing of reports after a command, and appliances whose profiles differ from the recorded ones. The dryer
that is not part of a WashTower, the WashTower washer and the mini washer have no recording; LG's SDK reads them with the
same profile as the recorded dryer and washer.

### Refrigerators

Neither Home Assistant nor LG's SDK publishes the profile of a real ordinary refrigerator. The `refrigerator` fixture is put
together from two sources: the resources, members and compartment names that `thinqconnect` 1.0.14 reads, and the ranges and
values of the example in LG's
[refrigerator profile](https://thinq.developer.lge.com/en/cloud/docs/thinq-connect/device-profile/refrigerator/), taken from
a search engine's extract because the page itself could not be opened. What the unchanged SDK reads from the fixture, and the
payloads it sends for it, are recorded like those of the others. They show that the plugin agrees with the SDK, not that a
real refrigerator sends this.

Assumed, and not seen on an appliance:

- the temperatures are in `temperatureInUnits`, as the SDK expects; LG's page also describes a `temperature` list, which the
  plugin does not read;
- a report carries the whole entry of a compartment or door with its `locationName`;
- while the unit is `F`, a report has only the Fahrenheit value;
- `usedTime` of the water filter counts months, as Home Assistant has it;
- the express functions can be set while the door is closed and the appliance is online, without a further condition.

### First check with a real appliance

What an account with a refrigerator and a washer shows when everything agrees, and what a difference points to:

| Appliance | Expected in Reeve | Check |
|---|---|---|
| Both | the instance is Healthy with two appliances and names no unsupported type | each appliance has its name from the ThinQ app; a change made at the appliance arrives within seconds, not only at the refresh |
| Refrigerator | an appliance with a target temperature for each compartment | the values equal those in the ThinQ app, and the ranges those the app allows. No compartments at all means the profile lacks `temperatureInUnits` |
| Refrigerator | a sensor with the door | opening and closing the door changes it, and one left open sends the event `DOOR_IS_OPEN` |
| Refrigerator | a switch with the express functions the model has | switching one on shows in the ThinQ app; setting it in the app shows in Reeve |
| Refrigerator | a new target temperature is accepted and shown within about 10 seconds | the ThinQ app shows it too; then set the old one again |
| Washer | an appliance that is `stopped` with the phase `power_off` when off, and no remaining time | during a programme: `running`, a phase such as `rinsing`, a remaining time that falls; at the end the event `WASHING_IS_COMPLETE` |
| Washer | start and stop, with remote start switched on at the washer | the property "Remote control enabled" follows the button; without remote start the command fails and says so |
| Washer | power on and off | whether switching on works at all from `power_off`, or is answered with 2302 and reported as unconfirmed |
