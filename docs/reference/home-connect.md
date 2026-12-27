# Home Connect internals

Configuration, devices and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.HomeConnect/README.md).

## Sign-in

The plugin uses the OAuth 2.0 device flow. The authorization code flow needs a redirect address registered with Home
Connect and `Plugins:OAuth:PublicBaseUrl` set in Reeve, and Home Connect documents no PKCE, without which Reeve runs such
a flow only for plugin types the operator allows. The device flow needs none of that, so it works in an installation
that nobody reaches from outside.

| Step | Request |
|---|---|
| Code | `POST /security/oauth/device_authorization` with the client ID and the scopes `IdentifyAppliance Monitor Control Settings` |
| Waiting | `POST /security/oauth/token` with `grant_type=device_code`, at the interval Home Connect names and 5 s slower after each `slow_down` |
| Renewal | `POST /security/oauth/token` with `grant_type=refresh_token`, the client ID and the client secret |

The code is kept in the memory of the pool process. When the process that asked for it is gone, the step shows a new
code. A setup with a new client secret renews the sign-in once before it saves the instance, because a wrong secret would
otherwise show only a day later. When the saved secret is kept, the plugin cannot see it in the setup, so it saves no
access token and the instance renews the sign-in when it starts.

An access token is renewed ten minutes before it expires, or after Home Connect refused it. The new tokens are saved in
the instance's configuration, and only when that still holds the refresh token they came from: when somebody signed in
again meanwhile, the newer sign-in stays. A save that failed is tried again every 15 s.

A refusal of the renewal (`invalid_grant`, or a refused client) raises the issue `SIGN_IN_REQUIRED`, marks the devices
unavailable and ends all requests until the instance is edited or restarted. An unreachable or busy sign-in server is a
connection failure like any other.

## Connection model

One replica holds the lease `home-connect:<instance id>`, which it probes every 15 s, and only that replica talks to Home
Connect and renews the sign-in. The others try to take the lease every 30 to 45 s. Commands and resyncs are forwarded to
the holder. Losing the lease does not mark the devices offline.

The holder opens the stream of all appliances, `GET /api/homeappliances/events`, before it reads them, so no change is
missed; events that arrive meanwhile are applied afterwards. For each connected appliance it reads:

| Resource | When |
|---|---|
| `/settings`, `/status`, `/commands` | always |
| `/settings/{key}` | for the power state and the set temperatures when the list leaves out their limits, once |
| `/status/{key}` | for the oven cavity temperature when the list leaves out its unit |
| `/programs` | for the types that have programmes |
| `/programs/available/{key}` | for each programme of an air conditioner, once |

A part Home Connect refuses is left out, or keeps its last known content. An appliance that turns out to be offline is
marked unavailable. An appliance is read again when it connects or is paired, at most eight times an hour.

Home Connect sends a keep-alive every 55 s. The stream is given up after 120 s of silence. A lost stream is opened again
after 10 to 15 s and the appliances stay available. When that fails too, they are marked unavailable and the pauses
double up to an hour, plus up to half of jitter. The pauses start over after a stream that lasted ten minutes.

Reads are spaced to at most 8 a second, 40 a minute and 800 a day; commands count but do not wait. The count starts at
zero with the instance. After an HTTP 429 nothing is sent for the time in `Retry-After`, or 60 s without one: reads wait,
and commands fail with the remaining time.

A resync within 15 minutes of the last full read publishes the known state again without a request.

## State

The rules follow Home Assistant's coordinator. A `STATUS` message changes a status, a `NOTIFY` a setting, an option or
the programme, an `EVENT` an event. The remaining time, the elapsed time and the progress are dropped when the active
programme changes or is not known, and when the operation state becomes inactive or ready. They are shown only in the
operation states run, pause and finished. A pause makes the resume command available.

| Canonical | Source |
|---|---|
| `remainingTime` | `BSH.Common.Option.RemainingProgramTime`. When its companion key `AutoCountingDeltaPerSecond` (or the older `AutoCountingDown` and `AutoCounting`) says that it counts, the plugin counts along and publishes once a minute |
| `mode` | The part of the programme key after `.Program.` in lower case with underscores. A favourite shows its base programme and is not offered |
| Temperatures | °C, or °F converted. A temperature without a unit has no value |
| Doors | `Refrigeration.Common.Status.Door.*` with the values of either enumeration. `BSH.Common.Status.DoorState` is left out for an appliance that has these |
| Light brightness | The setting in percent; with a custom ambient colour, the brightness of that colour |
| Properties | Everything else. Enumeration values and programme keys are shortened like `mode` |

The source time of a state is its time of receipt. Only the lease holder receives it, so one replica passes it.
`ReportedKeys` is not set.

It differs from Home Assistant in these points: programmes Home Assistant has no translation for are offered too; a
compartment door that reports the older `BSH.Common.EnumType.DoorState` values is read, as the API documentation asks,
where Home Assistant shows no state; and an event has no value until it is first reported, where Home Assistant assumes
`off`.

## Commands

A command is checked against the last known state and translated completely before its first request, so a refused command
sends nothing and costs no request. This matters because Home Connect blocks an application for ten minutes after ten
failed requests. The new state arrives as an event; nothing is assumed.

A refusal by Home Connect is reported as not carried out, with its reason. No answer, HTTP 408 and a server error are
reported as a timeout that says the command may have been carried out. So is a failure after the first request of a
command that needs several, with the number of steps that went through. Nothing is sent twice.

## Verification

No real appliance, no real account and not the vendor's simulator were used. The tests run the plugin against an HTTP
server in the test project that stands in for the API, the token endpoint and the event stream. It serves the fixtures
of Home Assistant's own tests and shares no code with the plugin. The expected values of the programme sequences are those
Home Assistant's tests state for the same events; Home Assistant itself was not run.

What this cannot show: whether Home Connect accepts the documented device flow for every kind of application, whether a
refresh token stays valid when it was replaced, how long it lasts, whether a stream ends when its access token expires,
and how real appliances react to a start without options or to switching an air conditioner on by its mode.

## Trying it with simulated appliances

The developer portal has simulated appliances, for which you need a developer account:

1. Sign in at [developer.home-connect.com](https://developer.home-connect.com) and open the simulators.
2. Take the client ID of an application. The portal's own application "API Web Client" is meant for the simulator; if
   Home Connect refuses it, register one with the OAuth flow Device Flow.
3. Add an instance in Reeve with the region **Simulated appliances of the developer portal** and that client ID, and sign
   in at the address Reeve shows.
4. Check that the simulated appliances appear and that the health says "Connected to Home Connect".
5. Change something in the simulator, such as a door or remote start, and check that Reeve follows within seconds.
6. In Reeve, choose a programme on the simulated dishwasher and send `start`, then `stop`. Switch remote start off in the
   simulator and check that a start is refused with a reason.
7. Leave the instance running for more than a day and check that it stays connected. That proves the renewal of the
   sign-in.

For an account with real appliances, repeat the steps with the region **Everywhere except China** and an application of
your own, and start with an appliance that is safe to run.
