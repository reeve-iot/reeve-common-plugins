# TP-Link Kasa and Tapo

Controls TP-Link Kasa and Tapo plugs, power strips, wall switches, dimmers, bulbs and light strips over the local
network, with energy metering. The TP-Link cloud is never contacted.

One instance serves all devices of one TP-Link account. It finds them by itself, and each becomes a device in Reeve.

## Requirements

- The devices are on your Wi-Fi, set up with the Tapo or Kasa app, and reachable from every Reeve backend replica:
  UDP and TCP port 9999 for older Kasa devices, UDP ports 20002 and 20004 and the device's HTTP port (80) for Tapo and
  newer Kasa devices.
- For Tapo and newer Kasa devices: the e-mail address and password of the TP-Link account they were set up with, and
  **Third-Party Compatibility** turned on in the app (Me, Third-Party Services). A device set up with another account
  needs an instance of its own.
- A Reeve host with Reeve SDK 1.16.0 support.

## Installation

Install **TP-Link Kasa and Tapo** from the plugin marketplace in Reeve, where the official index lists it, then add an
instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/tplink`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `Email` | Text, sensitive | no | | E-mail address of the TP-Link account. Upper and lower case count. |
| `Password` | Password, sensitive | no | | Password of the account. Enter both or neither; older Kasa devices need no account. |
| `DiscoveryMode` | Select | yes | `Search` | `Search` looks for devices by broadcast and at the listed addresses; `Listed` asks the listed addresses only. |
| `Addresses` | Text | no | | Comma-separated IPv4 addresses or host names of devices a broadcast does not reach, such as `192.0.2.30, 192.0.2.31`; at most 64. |
| `ScanIntervalMinutes` | Integer | no | `5` | How often the plugin looks for new and moved devices, 1–1440. |
| `PollIntervalSeconds` | Integer | no | `10` | How often each device is asked for its state, up to 3600. A value below 5 is raised to 5 with a warning. |
| `AllowOldTapoLogin` | Boolean | no | `false` | Allows the login of Tapo firmware from before 2023. See [The account](#the-account). |

A broadcast stays in its own network segment, and in a cluster it often does not leave the container network. List the
addresses then. A listed device needs a fixed address, which you reserve on your router.

Invalid configuration makes the instance NotConfigured with a message naming the field; starting it never fails.

### The account

The plugin uses the account only to sign in to the devices on your network. It is stored encrypted and never written to
a log, a health message or the diagnostics.

- With the current login (KLAP) the account does not leave the plugin: both sides prove that they know it. Someone who
  records a login can still try out passwords against the recording, so use a long password.
- The old Tapo login sends the password, encrypted with a key that the other side chooses, to whatever answers at the
  device's address. With `AllowOldTapoLogin` on, a computer on your network that poses as a Tapo device gets the
  password, also when all your devices use the current login. The plugin therefore refuses this login until you turn it
  on. Update the device's firmware instead when you can. A device that has used the current login is never signed in to
  with the old one.
- Older Kasa devices ask for no account at all: anyone on the network can switch them.

A device that rejects the account is not asked again for 15 minutes.

## Permissions

| Permission | Required | Used for |
|---|---|---|
| `http.outbound` | yes | The requests to Tapo and newer Kasa devices. The host list is `*`, because the devices are found at run time. |
| `storage` | no | Remembering the devices that were served, with their address and model but not the account, so that one that is off while the plugin starts is marked offline. A device that has not answered for 30 days is forgotten. |

Older Kasa devices and the search use raw sockets, which need no permission.

## Devices and capabilities

The device's `sourceId` is `tplink-<mac>`, with the MAC address in lower-case hex. Its name is the one given in the app.

| Device | Reeve device | Capabilities |
|---|---|---|
| Plugs: HS100, HS103, HS105, HS110, KP115, EP25, P100, P105, P110, P115 and similar | Outlet | `outlet.channels[1].isOn`; power, voltage, current and energy where the device measures them |
| Strips: HS300, KP303, P300, P304M and similar | Outlet with one channel per socket | `outlet.channels[n].isOn`, numbered from 1 as on the strip; the power, current and energy of a metering strip are the sums over its sockets, and each channel's state carries its own |
| Wall switches: HS200, HS210, KS200, S500 and similar | Switch | `switch.channels[1].isOn` |
| Dimmers: HS220, KP405, S500D and similar | Light | `light.isOn`, `light.brightness` |
| Bulbs and light strips: LB, KL, KB, L5 and L9 series | Light | `light.isOn`, `light.brightness`, `light.colorTemperature` and `light.color` where the lamp has them |

The plugin decides by what the device reports, not by the model name.

- **Energy** is the total since the last reset on Kasa devices with the Kasa command set, and the consumption of the
  current day on Tapo devices, which starts again at midnight. Voltage and current appear when the device reports
  them.
- **Setting a brightness, colour or colour temperature** switches the lamp on. A lamp shows either a colour or a white
  tone, so a command that asks for both is refused.
- **A command** is reported as done only when the device shows the requested state.

## Troubleshooting

| Message | Meaning | What to do |
|---|---|---|
| `The device rejected the TP-Link account…` | E-mail or password differ from the account the device was set up with. | Correct them; saving the settings tries again at once. After a password change at TP-Link, open the app once so the device learns the new one. |
| `The device refuses the local login. Turn on Third-Party Compatibility…` or `The device offers no local login that this plugin supports…` | The device's firmware accepts only TP-Link's own app. | Turn on Third-Party Compatibility in the app. The plugin tries again within 15 minutes, or at once when you save its settings. |
| `The device offers only the old Tapo login…` | Tapo firmware from before 2023. | Update the firmware, or accept the risk described under [The account](#the-account). |
| `This device needs the e-mail and password…` | No account is configured. | Enter it. |
| `<address>: no TP-Link device answered.` | Nothing answers the search at a listed address. | Check that the device is powered, the address is right and no firewall blocks the ports listed under [Requirements](#requirements). |
| `The last search was cut off after 2048 answers…` | Something floods the search with answers. | Find the source of the answers. |
| `…More than 8 addresses answered for it with the KLAP login within 15 minutes; the others are tried later.` | Many addresses answer in the name of the device. | Find the source of the answers. |
| `More than 8 different answers with the KLAP login carry the MAC address of this device.` | Something on the network answers in the name of the device. | Find the source of the answers. |
| `…An answer without the KLAP login was ignored.` | The device offers the KLAP login, or used it before, and something also answers under its MAC address without a login. | Solve the problem named before it, usually the account. Otherwise check what answers there. |
| `All 128 places are taken…` | More devices answer than one instance serves. | List the wanted addresses and set the discovery mode to `Listed`, or look for the source of the answers when you have fewer devices. |
| `Another device answers at this address than before.` | The router gave the address to another device. | Nothing, when the plugin searches the network: it finds the device at its new address. Otherwise correct the list. |
| `No TP-Link device was found…` | The broadcast reaches no device. | List the addresses. |

A command that fails says whether nothing was sent, the device refused it, or it may have been carried out.

How the plugin works inside is in the [TP-Link internals](../../docs/reference/tplink.md).
