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
otherwise show only a day later. A sign-in server that is busy or cannot be reached does not end the setup while the code
is valid: the step asks again after the time in `Retry-After`, or after the interval, and a sign-in that was granted is
kept until the check of the secret succeeds. When the saved secret is kept, the plugin cannot see it in the setup, so it saves no
access token and the instance renews the sign-in when it starts.

An access token is renewed ten minutes before it expires, or after Home Connect refused it. The new tokens are saved in
the instance's configuration, and only when that still holds the refresh token they came from: when somebody signed in
again meanwhile, the newer sign-in stays. A save that failed is tried again every 15 s.

Only `invalid_grant` and `invalid_client` end the sign-in: they raise the issue `SIGN_IN_REQUIRED`, mark the devices
unavailable and stop all requests until the instance is edited or restarted. After `invalid_grant` the plugin reads the
saved refresh token again, because another replica may have renewed it, and goes on with a different one. When it is the
same, the plugin asks once more at the next attempt before it gives up. Every other refusal, and a sign-in server that is
busy or cannot be reached, is a connection failure like any other. The next renewal waits at least the time in
`Retry-After`, or 60 s after an HTTP 429 without one.

## Connection model

One replica holds the lease `home-connect:<instance id>`, which it probes every 15 s, and only that replica talks to Home
Connect and renews the sign-in. The others try to take the lease every 30 to 45 s. Commands and resyncs are forwarded to
the holder. Losing the lease does not mark the devices offline.

The holder opens the stream of all appliances, `GET /api/homeappliances/events`, before it reads them, so no change is
missed. Reading runs beside the stream and never holds it up: events are applied at once, whether a read is under way or
waits for the limit. Those that arrived after a read began are applied again on top of its answer, so an older answer
never replaces a newer event. For each connected appliance the holder reads:

| Resource | When |
|---|---|
| `/settings`, `/status`, `/commands` | always |
| `/settings/{key}` | for the power state and the set temperatures when the list leaves out their limits, once |
| `/status/{key}` | for the oven cavity temperature when the list leaves out its unit |
| `/programs` | for the types that have programmes |
| `/programs/available/{key}` | for each programme of an air conditioner, once |

A part Home Connect refuses is left out. When the appliance had answered for that part before, its values are empty for
now and the appliance is read again, like after a failed read. An appliance that turns out to be offline is marked unavailable. A read that
fails in another way is tried again after 20 s, then with pauses that double up to an hour, while the stream and the
other appliances go on. An appliance is read again when it connects or is paired, or reports something while Reeve shows
it as offline, at most eight times an hour.

What is shown until the read is done:

| Appliance | Shown |
|---|---|
| Never read | Nothing; it appears after the read |
| Was available when the stream was lost | Its last values for up to 30 s. After that only what it reported since; the rest has no value |
| Was offline | Unavailable for up to 30 s. After that only what it reported since |

A light without a known power state is unavailable. The health message says how many appliances are being read, and is
degraded once one has waited five minutes or the limit holds up reads for more than two.

Events (keys with `.Event.`) are not part of this. The API cannot be asked for them, so a read leaves them alone: they
change only by an event, also `Off` and `Confirmed`, and are kept while the appliance is offline or the stream is down.

The last value of each event is saved under the setting `home-connect-events` of the instance, per appliance, when an
event changes it. A holder of the lease loads them before it opens the stream, so a restarted instance or a new holder
never publishes an appliance without its alarm. What remains is an event sent while no replica listens: it is lost.

| Case | What happens |
|---|---|
| The lease changes | The new holder marks the record as its own when it loads it. A replica writes only while it holds the lease and the record is still its own |
| An appliance leaves the account | Its saved events are dropped with it. Those of an appliance the instance has not seen since its start, for example after a sign-in with another account, are dropped once the list has lacked it for six hours; they are never shown, because they belong to its `haId` |
| A save fails | The health is degraded, and it is tried again every 15 s |
| The setting cannot be read or written at the start | A connection failure like any other: nothing is published, and the plugin tries again |
| The saved data is damaged | It is dropped with a warning in the log. The appliances work, and the health is degraded until the next restart, because an empty `appliance.error` then proves nothing |

A replica that loses the lease forgets all appliances with their values, because the next holder sees the changes. When
it takes the lease again it loads the saved events and publishes an appliance only after reading it.

While the programmes of an appliance are unknown, the plugin refuses `appliance.mode`, `selectProgram`, `setOption`, the
temperature and fan mode of an air conditioner, and a `start` without a programme.

For the replay the last report of each key is kept, so the memory it takes does not grow with the waiting time.

A `DEPAIRED` message removes an appliance at once. One that is only missing from the list of the account is marked
unavailable, and the list is asked for again after 10 s, then with pauses that double up to an hour. It is removed when a
list still lacks it six hours after the first that did. An empty list, or one with an entry the plugin cannot read, never
counts for a removal. An answer without a list is a failed read. An appliance that reports something meanwhile is there
again. The plugin knows only the appliances it has seen since the instance started or took the lease, so one that left
before that stays in Reeve.

Home Connect sends a keep-alive every 55 s. The stream is given up after 120 s of silence. A lost stream is opened again
after 10 to 15 s and the appliances stay available. When that fails too, they are marked unavailable and the pauses
double up to an hour, plus up to half of jitter. The pauses start over after a stream that lasted ten minutes.

A resync publishes the known state again. When the last full read is 15 minutes old or more, it also reads everything
again, without waiting for the end of that.

## Request limits

Home Connect documents these limits, each per client ID and account:

| What | Limit |
|---|---|
| Requests | 1,000 a day, 50 a minute, 10 a second with bursts of 20 |
| Starting and stopping programmes | 5 starts and 5 stops a minute |
| Renewing the sign-in | 10 a minute, 100 a day |
| Event streams | 10 at the same time; opening one counts as one request |
| Failed requests | 10 in a row block the client for 10 minutes |

An HTTP 429 for a limit over time names the wait in `Retry-After`.

The plugin spaces its reads to at most 8 a second, 40 a minute and 800 a day. Commands and opening the stream count but
do not wait for these. After an HTTP 429 the plugin sends nothing for the time in `Retry-After`, or for 60 s without one,
doubling up to an hour while the refusals go on. Reads and a new stream then wait, and commands fail with the remaining
time.

The count is saved under the setting `home-connect-requests` of the instance: per minute for the last day, with the end of
a pause Home Connect asked for. It is saved after every tenth read, every 15 s when it changed, and when the instance
stops. A replica that lost the lease does not write it any more. The replica that takes the lease loads it, so neither a restart nor a takeover starts at zero.
A process that is killed loses the requests of the last seconds. Two instances with one client ID do not see each other's
count.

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
where Home Assistant shows no state; an event has no value until it is first reported, where Home Assistant assumes
`off`; and a programme that the appliance reports as not available (`constraints.available`) is not offered, and a command
for it is refused.

## Commands

A command is checked against the last known state and translated completely before its first request, so a refused command
sends nothing and costs no request. The new state arrives as an event; nothing is assumed.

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
