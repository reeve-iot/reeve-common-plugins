# Home Connect

Connects the appliances of a Home Connect account (Bosch, Siemens, Neff, Gaggenau and other BSH brands) through the
official [Home Connect API](https://api-docs.home-connect.com/): dishwashers, washers, dryers, ovens, microwaves, hobs,
hoods, coffee machines, fridges, freezers, wine coolers, warming drawers, cleaning robots and air conditioners. One
instance is one Home Connect account.

The plugin works through the manufacturer's cloud, so it needs an internet connection. It ports the behaviour of Home
Assistant's `home_connect` integration and of its library aiohomeconnect (both Apache-2.0).

## Requirements

- Appliances paired with a Home Connect account in the Home Connect app.
- An application of your own in the [Home Connect developer portal](https://developer.home-connect.com). Reeve ships
  none, because the [developer agreement](https://developer.home-connect.com/developer_agreement) forbids passing a
  client ID on to others. See [Terms of Home Connect](#terms-of-home-connect).
- The Reeve backend reaches the API host of the region over HTTPS. Reeve needs no public address.
- A Reeve host with Reeve SDK 1.16.0 support.

## Terms of Home Connect

Home Connect has not sanctioned this plugin. You register your own application, so you conclude the
[developer agreement](https://developer.home-connect.com/developer_agreement) yourself and answer for keeping to it. Read
it before you register. Its clause 2.1 says:

> This Agreement shall only apply to business Users. HC will not conclude any agreements based on these provisions with
> consumers within the meaning of Section 13 of the German Civil Code (Bürgerliches Gesetzbuch, “BGB”).

Home Connect's page on the [EU Data Act](https://developer.home-connect.com/eu_data_act) says that its EU Data Act
agreement "differs depending on the type of Developer Account you set up, whether it is an Individual/Open-Source account
or a Corporate account".

## Installation

Install **Home Connect** from the plugin marketplace in Reeve. The release artifact is
`ghcr.io/reeve-iot/reeve-common-plugins/home-connect`.

## Configuration

1. In the developer portal, register an application and choose the OAuth flow **Device Flow**. It asks for no redirect
   address.
2. In Reeve, add an instance and enter the region, the client ID and the client secret.
3. Reeve shows an address and a code. Open the address in a browser on any device, compare or enter the code, and sign
   in with the Home Connect account. The code is valid for a few minutes. Reeve goes on by itself.

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `Region` | Select | yes | `world` | `world` (`api.home-connect.com`), `china` (`api.home-connect.cn`) or `simulator` (the simulated appliances of the developer portal) |
| `ClientId` | Text | yes | | The client ID of your application |
| `ClientSecret` | Password | except for `simulator` | | The client secret of the same application. Home Connect asks for it every time the sign-in is renewed, so the setup tries it once |

The sign-in fills in `RefreshToken`, `AccessToken` (both stored as secrets) and `AccessTokenExpires`.

Editing the instance signs in again. An empty client secret then keeps the saved one, as long as the client ID and the
region stay the same.

## Permissions

| Permission | Why |
|---|---|
| `http.outbound` (required) | to reach Home Connect. The hosts are `api.home-connect.com`, `api.home-connect.cn` and `simulator.home-connect.com` |
| `settings` (required) | to save the renewed sign-in: an access token lasts a day, and Home Connect sends a new refresh token with each one. The count of requests and the last alarms of the appliances are saved there too |

## Devices

An air conditioner is a thermostat, every other appliance an appliance. An appliance that is offline when Reeve first
sees it appears once it connects; its number is in the health message until then.

| Member | Home Connect |
|---|---|
| `appliance.operationalState` | `stopped` for inactive, ready and finished, `running`, `paused` and `error`. A delayed start, a required action and an abort have no value here; the property `BSH.Common.Status.OperationState` names them |
| `appliance.mode` | The running programme, or else the selected one, named after its key: `eco_50`, `heating_mode_hot_air`. Setting it selects the programme |
| `appliance.command` | `start` starts the selected programme, or the one sent in the same command; `pause` and `resume` are offered where the appliance has them; `stop` |
| `appliance.remainingTime`, `appliance.phase` | While a programme runs, is paused or has finished |
| `appliance.error` | What needs attention now, such as an open freezer door or an empty water tank |
| `appliance.isOn` | The power state. It can be set where the appliance names a state for off |
| `appliance.channels[n].targetTemperature` | The set temperature of a compartment: 1 refrigerator, 2 freezer, 3 bottle cooler, 4 to 6 left, common and right chiller, 7 to 9 wine compartments |
| `appliance.channels[10]` | The temperature and the set temperature of the oven cavity, read-only |
| `climate.mode`, `climate.targetTemperature`, `climate.fanMode` | The programme, the set temperature and the automatic fan of an air conditioner; `system_off` switches it to standby |

Doors of cooling compartments are contact sensors of their own, and the interior, exterior, functional and ambient
light are lights of their own, where the appliance has them. The appliance class is given for washers, washer dryers
(as washers), dryers, dishwashers, ovens, microwaves, hobs and cooling appliances; Reeve has none for the others.

Every other status, setting, option and event Home Connect reports is a read-only property under its Home Connect key,
for example `BSH.Common.Status.DoorState`, `BSH.Common.Option.ProgramProgress` or
`Dishcare.Dishwasher.Event.SaltNearlyEmpty`. A property appears when the appliance first reports it. Events have the
values `present`, `confirmed` and `off`.

### Starting a programme

Home Connect starts a programme only when **remote control** and **remote start** are on at the appliance. Remote start
is switched on at the appliance and usually ends by itself after 24 hours. The plugin refuses a start without them and
sends nothing. A programme that the appliance does not let anybody select in advance has to be sent together with the
start.

`start` sends the programme without options, as Home Assistant does, so the appliance uses its own defaults. Use the raw
command `startProgram` to set a temperature or a duration.

### Raw commands

For everything a Reeve device has no member for. A programme is its name in `appliance.mode` or its Home Connect key.

| Command | Payload |
|---|---|
| `startProgram`, `selectProgram` | `{"program":"heating_mode_hot_air","options":[{"key":"Cooking.Oven.Option.SetpointTemperature","value":180}]}`; `options` may be left out |
| `setOption` | `{"key":"BSH.Common.Option.Duration","value":600}`, for the running programme, or else the selected one |
| `setSetting` | `{"key":"BSH.Common.Setting.ChildLock","value":true}` |
| `runCommand` | `{"key":"BSH.Common.Command.OpenDoor"}`, when the appliance offers the command |

The keys and values are in the [API documentation](https://api-docs.home-connect.com/programs-and-options/).

## Request limits

Home Connect allows a client ID 1,000 requests per account and day and 50 a minute. The plugin polls nothing: it reads
every appliance once, with about five requests each, and then listens to one event stream. Opening the stream counts as
one request; the events themselves cost nothing. The plugin reads at most 40 times a minute and 800 times a day, so
commands still get through. An appliance that connects more than eight times within an hour is not read again until the
hour is over.

When a limit is reached:

| | |
|---|---|
| Waits | Reading appliances, at the start and after a lost connection. An appliance that was not read yet appears later |
| Does not wait | Changes that appliances report. They reach Reeve at once |
| Refused | Commands, but only after Home Connect itself refused a request. The message says how long that lasts |

Values the plugin cannot confirm are not shown as current. An appliance whose reading takes more than 30 seconds after a
lost connection keeps only what it has reported since; the other values are empty until it is read. Until then Reeve
also refuses to select a programme or to set an option, because it does not know which programme is running.

Alarms and other events, such as "The freezer is too warm", are different: Home Connect reports them once and cannot be
asked for them. Reeve saves the last one it was told and keeps it through a lost connection, a restart and a change of
the replica, until the appliance reports a change. What an appliance reports while no Reeve replica is connected is
lost: an alarm that begins then is not shown, and one that ends then stays until the appliance reports it again.

The plugin saves its count of requests in Reeve, so a restart continues it instead of starting at zero.

**Use one client ID per instance.** Every instance counts only its own requests. Several instances that share a client ID
for the same account, or another program that uses it, can together exceed the limits although each stays below them.
Home Connect then refuses requests of all of them, commands included, for up to a day. Register one application for each
instance, and one for each other program.

## Troubleshooting

| What you see | What to do |
|---|---|
| Setup: "Home Connect refused the application" | Check the client ID and the region, and that the application uses the Device Flow. A new application may need some time before Home Connect knows it |
| Setup: "does not accept the client ID or the client secret" | The client secret is wrong |
| Setup: the page keeps waiting after you signed in | Home Connect is busy or cannot be reached. The page goes on by itself and does not need another sign-in |
| The problem `SIGN_IN_REQUIRED`, the instance is unhealthy | Home Connect no longer accepts the sign-in, or the client secret was changed. Edit the instance and sign in again |
| "The request limit of Home Connect is used up" | Wait until the time in the message; changes still arrive. If it comes back, look for an appliance that keeps losing its connection, or another program with the same client ID |
| "Remote start is not allowed" | Allow remote start at the appliance |
| "appliance(s) still have to be read" | Reading has waited for more than five minutes. The log names the reason when Home Connect refused a request |
| Values of an appliance are empty after a lost connection | It has not been read again yet; the health message says how many are waiting |
| A programme is missing from the list | The appliance reports that it is not available now. The list is read again when the appliance connects |
| "missing from the list of the account" | Home Connect no longer lists an appliance. It is unavailable, and is removed when it is still missing after six hours. The last appliance of an account stays, because an empty list never removes anything; delete it in Reeve |
| An appliance you removed from the account while Reeve was stopped is still there | Delete it in Reeve. Reeve removes it by itself only when the instance has seen it since its start |
| "it is not known which programme is running" | The appliance still has to be read after a lost connection. Try again when the health message no longer says that it is being read |
| An appliance is missing | It has not been connected since the instance started. Switch it on and check the connection in the Home Connect app |
| An appliance is unavailable while it is off | Some appliances leave the network when they are switched off |
| "The alarms of the appliances could not be saved" | Look at the backend log. The plugin keeps trying |
| "The saved alarms were damaged" | An alarm that began earlier may be missing, so check the appliances themselves. The message goes away with the next restart |
| "The saved alarms of the appliances could not be read" | Reeve's database did not answer. No appliance is shown until it does; the plugin keeps trying |
| "The renewed Home Connect sign-in could not be saved" | Look at the backend log. The plugin keeps trying; if Reeve restarts before it succeeds, you may have to sign in again |

## More

How the plugin works inside, and how to try it with simulated appliances, is in
[Home Connect internals](../../docs/reference/home-connect.md).
