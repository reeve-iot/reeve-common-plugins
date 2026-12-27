# LG ThinQ

Watches and controls the LG appliances of one ThinQ account through LG's official ThinQ Connect cloud API. LG pushes
changes as they happen, so the plugin makes few calls. It needs the internet and LG's cloud; nothing is read from the
appliances over the home network. For LG televisions use Reeve's `webostv` plugin.

One instance is one LG account.

## Requirements

- The appliances are registered in the LG ThinQ app.
- A personal access token (PAT). Sign in at <https://connect-pat.lgthinq.com> with the same LG account, choose *Add new
  token*, select every feature, and copy the token.
- LG's API key for ThinQ Connect, the `x-api-key` that every request carries beside the token. It is not personal and does
  not identify you. LG gives one fixed value in its
  [API documentation](https://smartsolution.developer.lge.com/en/apiManage/thinq_connect), under the header `x-api-key` of
  any call, and LG's official Python SDK (`thinqconnect`) carries one. The plugin has no key built in. LG's documentation
  tells callers to use the key; no statement by LG about third-party products that use it was found.
- A Reeve host with Reeve SDK 1.16.0 support, whose backend can reach LG on port 443 (HTTPS) and the AWS IoT server
  that LG names on port 8883 (MQTT over TLS).

LG's terms for the token: "The Identification tokens can only be used for personal and non-commercial purposes. To develop
additional services not sanctioned by LG Electronics, the developer must discuss the matter regarding the additional
services with LG Electronics, and then acquire a written consent from LG Electronics."
([LG ThinQ API](https://smartsolution.developer.lge.com/en/apiManage/thinq_connect)) LG's
[overview](https://smartsolution.developer.lge.com/en/apiManage/landing) adds "Call Limit Applies", without a figure.
You use the plugin with your own token, and keeping to LG's terms is your responsibility. LG has not
sanctioned this plugin.

## Installation

Install **LG ThinQ** from the plugin marketplace in Reeve, where the official index lists it, then add an instance under
Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/lg-thinq`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `AccessToken` | Password | yes | | The personal access token. Reeve stores it encrypted. |
| `ApiKey` | Password | yes | | LG's API key for ThinQ Connect, see [Requirements](#requirements). Reeve stores it encrypted. There is no default. |
| `Country` | Text | yes | | Two-letter ISO code of the country the LG account is registered in, such as `PL`, `US` or `KR`. It selects LG's server for Asia and the Pacific, the Americas, or Europe, the Middle East and Africa. |
| `RefreshIntervalMinutes` | Integer | no | `60` | How often the device list and every state are read again, to catch what the push connection missed. A value below 15 is raised to 15 with a warning; one above 1440 (a day) is refused. |

Invalid configuration makes the instance NotConfigured with a message naming the field.

## Permissions

| Permission | Why |
|---|---|
| `http.outbound` to `api-kic.lgthinq.com`, `api-aic.lgthinq.com` and `api-eic.lgthinq.com`, required | LG's three regional API servers. An instance uses the one of its country. |
| `settings`, required | Keeps the client id by which LG knows this instance, encrypted. LG warns that creating many clients can get the calls blocked, so the id is created once and used from then on. |

The push connection is a socket of the plugin's own and needs no permission. Its certificate is checked against the
backend's trust.

## Devices and capabilities

What a device offers follows the profile LG publishes for the appliance. `<id>` is LG's device id.

| LG appliance | Reeve device | `sourceId` | Capabilities |
|---|---|---|---|
| Air conditioner | Climate | `lg-thinq:<id>` | off, cool, heat, auto, dry, fan only; target and current temperature; fan mode; vertical and horizontal swing; humidity. Read-only properties: LG's job mode, detailed wind strength, energy saving, filter hours |
| Air conditioner with an air quality sensor | Sensor | `lg-thinq:<id>:air` | PM1, PM2.5, PM10; read-only properties: overall air quality, monitoring |
| Air purifier | Air purifier | `lg-thinq:<id>` | on and off; fan mode; LG's modes as presets; humidity, PM1, PM2.5, PM10, air quality |
| Dehumidifier | Humidifier, class `dehumidifier` | `lg-thinq:<id>` | on and off; target and current humidity; LG's modes; read-only property: wind strength |
| Cooker hood | Fan and Light | `lg-thinq:<id>` and `lg-thinq:<id>:lamp` | fan on, off and speed in percent; lamp on, off and brightness in percent |
| Refrigerator | Appliance, class `refrigerator` | `lg-thinq:<id>` | target temperature of the fridge, the freezer and a convertible compartment; read-only properties: fresh air and water filters, eco-friendly mode, energy saving, Sabbath mode |
| Refrigerator with a door sensor | Sensor | `lg-thinq:<id>:door` | door open |
| Refrigerator with express functions | Switch | `lg-thinq:<id>:express` | express mode, quick freeze and express cool, each a channel |
| Kimchi refrigerator | Appliance, class `refrigerator` | `lg-thinq:<id>` | read-only: target temperature or temperature level of each compartment, filters |
| Washer, WashTower washer | Appliance, class `laundry_washer` | `lg-thinq:<id>`, and `lg-thinq:<id>:mini` for a mini washer | start and stop; power; state, phase, remaining time, error; read-only properties: remote control enabled, cycles |
| Dryer, WashTower dryer | Appliance, class `laundry_dryer` | `lg-thinq:<id>` | as the washer |

An appliance with an energy meter also has read-only properties, in Wh: the usage on the last full day with its date, the
usage of that day's month, and of the month before. They are read once a day.

What LG notifies the phone app of, such as `WASHING_IS_COMPLETE`, `WATER_IS_FULL` or `DOOR_IS_OPEN`, arrives as a device
event of type `raw` with that code.

An air conditioner has a target temperature only while it cools, heats or runs in automatic mode, and takes one only then.
A command that names a mode switches an air conditioner on first. LG's energy saving mode is shown as cool; in modes
Reeve has no word for, such as air cleaning, the mode has no value and the job mode property names it. A wind strength
between LG's low, medium and high has no fan mode.

A reading the appliance does not give is left without a value, never zero.

## Health

| State | When |
|---|---|
| NotConfigured | invalid configuration, or a permission is not granted |
| Unknown | not started, or waiting for the first answer from LG |
| Healthy | connected, with the number of appliances, the types that are not supported, and how often the push connection was closed in the last hour; or another replica holds the connection |
| Degraded | LG cannot be reached, the call limit is used up, the push connection is down or keeps being closed, or LG fails for single appliances, which are named |
| Unhealthy | LG refuses the token, the API key, the country or the account, or the stored client id cannot be decrypted |

An appliance that LG gives an error for does not affect the others.

An appliance that LG has lost contact with is offline in Reeve. All are offline when LG's API has failed twice in a row
and the push connection is down too.

## Limits

- No LG account and no real appliance was available when this plugin was written. It is tested against a simulated cloud
  with Home Assistant's recorded appliances; see the [reference page](../../docs/reference/lg-thinq.md#verification).
- LG limits the number of API calls and does not publish the figure.
- Not supported: wine cellars, ovens, cooktops, microwave ovens, dishwashers, the Styler, shoe care,
  robot and stick vacuum cleaners, humidifiers, the air purifying fan, ceiling fans, ventilators, system boilers, water
  heaters, water purifiers, home brew and plant cultivators, the WashTower that LG lists as one appliance, and the washer
  combo. The health message names the types your account has.
- Not supported on an air conditioner: separate heating and cooling temperatures, timers, starting air cleaning, energy
  saving, the display light, and the wind directions other than the two swings.
- A refrigerator reports the temperatures that are set, not those measured inside: LG's API has no measured ones. It has one
  door reading for the whole appliance. The mode of the fresh air filter, eco-friendly mode, energy saving and Sabbath mode
  are shown but not set.
- Refrigerator support is built from LG's documentation and SDK without a recorded appliance; see
  [what to check](../../docs/reference/lg-thinq.md#first-check-with-a-real-appliance).
- Not supported on the others: timers and delayed start, the wind strength of a dehumidifier, and the choice of a washing
  or drying programme, which LG's API does not offer.
- LG also offers values that Reeve neither shows nor sets: the total pollution figure, odour and the levels of single
  particle sizes, the numbered wind steps, the time a cycle takes in total, the detergent setting, and every timer.
- Temperatures are read and set in Celsius.
- After a command Reeve shows the old state until LG reports the new one, which takes up to about 10 seconds.
- Stopping or deleting an instance releases nothing at LG. The event subscriptions run out within 24 hours; the
  registered client and the notification subscriptions stay. LG's documentation names no maximum number of clients. Add
  an account once and keep the instance; every deleted and newly added instance leaves one more client behind. What stays
  registered cannot be removed by hand through the plugin: LG's call for it, `DELETE /client`, needs the client id, which
  the plugin stores encrypted and never shows.
- Only one Reeve may run an instance. A restored backup running beside the original uses the same client id, and LG
  closes the push connection of one whenever the other connects.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| Unhealthy: `LG refuses the access token …` | The token was deleted or copied incompletely. Create a new one and set it in `AccessToken`. |
| Unhealthy: `LG refuses the API key …` or `… which points to the API key …` | `ApiKey` is not the value LG gives in its documentation, or LG has changed it. Copy it again. With the second message, check the token too. |
| Unhealthy: `… in this country …` or `… from another region …` | `Country` is not the country of the LG account. |
| Unhealthy: `LG asks for its terms to be accepted …` | Open the LG ThinQ app and accept the new terms. |
| Unhealthy: `The stored client id … cannot be decrypted …` | Reeve's encryption keys were lost or replaced. Restore them. Only if that is impossible, delete the instance and add it again: that registers one more client at LG, and LG warns that many clients can get the calls blocked, so do not repeat it. |
| Degraded: `The account has used up the number of API calls LG allows …` or `LG does not allow this API call at the moment …` | The plugin makes no call for an hour, commands included, and then tries again; pushed changes still arrive. Raise `RefreshIntervalMinutes`, and check what else uses the same account. |
| Degraded: `LG's push connection is down …` | The backend cannot reach LG's AWS IoT server on port 8883, or that server refused the certificate. Check the firewall. A certificate that is refused for a day is replaced, at most once a day; a restart of the instance does it at once. |
| Degraded: `LG's push server closed the connection … times in a row …` | Most likely another Reeve host runs the same instance, for example a restored backup. Stop one of them. The message goes away once a connection has lasted an hour. |
| Degraded: `… failed. … The other appliances are not affected.` | LG gives an error for the appliance named there. The plugin asks again by itself, at least once an hour. If it stays, check that the appliance works in the ThinQ app. |
| A command fails with `Remote control is switched off at the appliance …` | Switch on remote start at the washer or dryer. |
| A command fails with `… does not include control of appliances …` | Create a token with every feature selected. |
| A command fails with `LG did not confirm the command …` or `It is not known whether …` | It may have been carried out. Look at the appliance before you repeat it. |
| An appliance is missing | Its type is not supported (see the health message), or it is not in the LG ThinQ app of this account. A new appliance appears at the next refresh, or at once with Resync. |

## How it works

The calls, the push connection and the mapping are described in the [reference page](../../docs/reference/lg-thinq.md).
