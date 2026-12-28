# HomeKit Device

Pairs Reeve with a HomeKit accessory or bridge over the local network and controls it directly, as a HomeKit
controller of its own. No Apple home hub, Apple account or cloud is involved: the plugin speaks the HomeKit
Accessory Protocol over IP to the accessory, keeps one encrypted connection open, receives the changes the
accessory pushes and sends commands back.

One instance is one pairing: a single accessory, or a bridge with every accessory behind it. An accessory accepts
one first pairing, so it must not be paired with Apple Home or another controller when Reeve pairs with it. Reset
it, or remove it from the other controller, first.

This plugin is not certified by, endorsed by or affiliated with Apple. HomeKit is a trademark of Apple Inc.

Only accessories that speak HomeKit over IP (Wi-Fi or Ethernet) are supported. Bluetooth LE and Thread accessories
are not.

## Requirements

- An accessory or bridge that every Reeve backend replica can reach over TCP, since any replica may become the one
  that connects.
- The accessory's eight-digit setup code, printed on it or shown by it.
- A Reeve host with Reeve SDK 1.17.2 support.

## Installation

Install **HomeKit Device** from the plugin marketplace in Reeve, where the official index lists it, then add an
instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/homekit-controller`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `Host` | Text | yes | | The accessory's IP address or host name, without a scheme, path or port. An IPv4 address must be in plain dotted decimal form. |
| `Port` | Integer | no | | The accessory's HomeKit TCP port, 1–65535. Empty means the port is looked up over mDNS before every connection. |
| `PollIntervalSeconds` | Integer | no | `60` | How often every value is read again, besides the changes the accessory pushes. A value below 10 is raised to 10 with a warning, and one above 3600 is refused. |

Invalid configuration makes the instance NotConfigured with a message naming the problem; starting it never fails.

Many accessories pick a new port whenever they restart and announce it over mDNS (`_hap._tcp`). Leave `Port` empty
where multicast reaches the backend. Set it where it does not, for example across VLANs or when the backend runs in a
container network, and give the accessory a fixed port if it offers one. With `Port` empty the plugin looks for an
accessory that announces the configured address, and once paired for the one with the paired HomeKit identifier there,
so several accessories may share the address after pairing. It always connects to the configured address.

Some older accessories carry an Apple authentication coprocessor and expect another pairing method. They say so in
their announcement, so leave `Port` empty while pairing one.

## Pairing and unpairing

A new instance reports NotConfigured with "Not paired yet" until it is paired. Run the instance action **Pair
accessory** and enter the setup code. The code is used for that one exchange and is not stored. The long-term keys the
pairing produces are kept in the plugin's object storage, one entry per instance, marked sensitive so Reeve encrypts
them, and the accessory's devices appear within a few seconds.

| Message | Meaning |
|---|---|
| "The accessory did not accept the setup code." | The code is wrong. The form asks again. Accessories block pairing after several wrong codes until they are restarted. |
| "The accessory is already paired with another controller…" | Remove it from the other controller or reset it. |
| "The accessory has blocked pairing after too many failed attempts…" | Restart or reset the accessory. |
| "No HomeKit accessory at … answered the mDNS query…" | `Port` is empty and no announcement for the address was heard. Set `Port` when multicast does not reach the backend. |
| "Several HomeKit accessories answer at …" | `Port` is empty and more than one accessory announces the address, such as the child bridges of one server. Set `Port` to one of the ports the message lists. |
| "The accessory did not confirm the pairing…" | The connection was lost at the last step, so the accessory may hold the pairing. Run **Unpair accessory** to withdraw it, then pair again. If Unpair cannot reach that accessory or is refused, the key stays; deleting it with **Forget** makes a reset necessary if the accessory did take the pairing. |
| "What answers at … does not know the unfinished pairing…" | Another accessory has the address, or the accessory never took the pairing. Correct `Host` if the address is wrong. If it is right, tick **Forget**; an accessory that did take the pairing then needs a reset. |
| "The accessory … was not found at …" | `Port` is empty and the paired accessory does not announce itself at the address. Another device may have the address now: check it and correct `Host`. Set `Port` when multicast does not reach the backend. |
| "The accessory did not confirm the removal…" | The connection was lost while unpairing, so the pairing may be gone. Run **Unpair accessory** again: it deletes the stored keys when the accessory no longer holds the pairing. |
| "The accessory accepted the pairing, but its keys could not be stored…" | Reeve's object storage failed at the last step. Run **Unpair accessory**, then pair again. |
| "This instance is already paired." | Run **Unpair accessory** first. |

**Unpair accessory** removes the pairing from the accessory, deletes the stored keys and removes the accessory's
devices from Reeve. When the accessory cannot be reached the action changes nothing, unless **Forget** is ticked: then
the keys are deleted although the accessory was not told, and an accessory that still holds the pairing needs a factory
reset before it can be paired again. **Forget** also clears a stored pairing that can no longer be read.

Deleting a running instance also removes the pairing from the accessory. A pairing that is still running is stopped, or
finished and then removed. When the accessory cannot be reached, or the instance is disabled, the instance is deleted all
the same and the accessory keeps the pairing; it then needs a factory reset before it can be paired again.

The plugin removes only devices it has announced since the backend started. A device that left its bridge, or an
accessory that was unpaired with **Forget**, while the plugin had no connection stays in Reeve and is deleted there.

## Permissions

| Permission | Required | Why |
|---|---|---|
| `storage` | yes | Keeps the pairing keys. Without it the instance reports NotConfigured and refuses to pair. |

The plugin opens raw TCP connections and sends mDNS queries, neither of which is subject to the host's outbound
HTTP host list.

## Devices and capabilities

Each supported service of an accessory becomes a device. Sensor services of one accessory become one sensor
device, its outlets one outlet device with a channel per outlet, and its switches one switch device with a channel
per switch. A capability is declared only when the service carries the characteristic, and is controllable only
when the accessory allows writing it.

| HomeKit service | Reeve device | Capabilities |
|---|---|---|
| Lightbulb | Light | on/off, brightness, colour (hue and saturation), colour temperature |
| Outlet | Outlet | on/off per channel |
| Switch | Switch | on/off per channel |
| Thermostat | Climate | mode (off, heat, cool, auto), running state, current and target temperature, heating and cooling setpoint, current and target humidity |
| Temperature, Humidity, Light, Motion, Contact, Occupancy, Leak, Air Quality and Carbon Dioxide Sensor | Sensor | temperature, humidity, illuminance, motion, contact, occupancy, leak, PM2.5, PM10, VOC, CO₂, tamper |
| Smoke Sensor, Carbon Monoxide Sensor | Smoke and CO detector | smoke, carbon monoxide, CO level |
| Lock Mechanism | Lock | locked, unlocked, locking, unlocking, jammed, unknown; lock and unlock |
| Window Covering, Window | Cover | position, open, close, stop (when the accessory can hold), moving, tilt |
| Garage Door Opener | Cover (garage) | open, close, opening, closing, stopped; no position |
| Fan, Fan v2 | Fan | on/off, speed, oscillation, direction |
| Valve | Valve | open/close, and whether water has followed the command |
| Security System | Alarm control panel | disarmed, armed home, away and night, triggered; arm and disarm |
| Battery | on the devices above | battery level and low battery, where the device type has them |

Every device also carries the accessory's manufacturer, model and firmware revision as read-only properties
(`homekit.manufacturer`, `homekit.model`, `homekit.firmwareRevision`). Covers add `homekit.obstructionDetected`,
and an air quality sensor adds `homekit.airQuality`, the accessory's own five-step grade.

A device's `sourceId` is `homekit:<accessory identifier>:<accessory number>:<service number>`, or `…:sensor`,
`…:outlet`, `…:switch` and `…:smoke` for the merged devices. A channel number is the service's number on the
accessory, so it does not change when the accessory adds or removes other services.

Not supported: Bluetooth LE and Thread accessories, cameras and video doorbells, televisions and speakers,
programmable switches and doorbell presses, heater coolers, humidifiers, air purifiers, irrigation systems and
faucets, vendor-specific characteristics such as energy metering, and the identify action. An accessory with two
sensor services of the same kind reports only the first. Services the plugin does not support are ignored and do
not prevent the rest of the accessory from working.

## Health

| Status | Meaning |
|---|---|
| Healthy | Connected, and the last read succeeded within three poll intervals. A replica that does not hold the connection reports Healthy with a follower note. |
| NotConfigured | The configuration is invalid, the `storage` permission is missing, or the instance is not paired yet. |
| Degraded | Connecting, or the connection failed and is being retried; the message has the reason. |
| Unhealthy | What answers at the address does not accept the stored pairing. Check first that the address still belongs to the accessory. If it does, the accessory was reset or the pairing was removed elsewhere: run **Unpair accessory** with **Forget** ticked and pair again. |

## Troubleshooting

- **"The paired accessory is no longer at …".** The accessory got another address. The message lists the new one; put
  it in `Host`, or reserve the address in the router.
- **"Another accessory than the paired one answers at …".** The address now belongs to another accessory. Correct
  `Host` and keep the pairing. Do not tick **Forget**: the paired accessory would then need a reset.
- **A command fails with "It may have been executed".** The accessory received the command but its answer was lost.
  Check the device before sending the command again.
- **One device of a bridge is unavailable while the others work.** The bridge answers that it cannot reach that
  device. The device returns with the first poll it answers.
- **Devices go unavailable after the accessory restarts.** The accessory came back on another port. Leave `Port` empty
  so it is looked up, or fix the accessory's port.
- **Commands fail with "The accessory connection is not open".** The instance is not paired, is still connecting or is
  reconnecting after a failure. The command was not sent.
- **A command is refused with "does not support the capability".** The device does not have that capability, or the
  accessory does not allow writing it. Nothing was written, not even the other values of the same command.
- **A device disappears.** The accessory or bridge no longer lists it. The plugin reads the accessory's device list on
  every connection and removes what is gone.
