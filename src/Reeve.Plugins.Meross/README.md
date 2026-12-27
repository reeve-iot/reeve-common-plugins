# Meross

Controls one Meross device directly over the local network, with the HTTP interface every Meross device serves on
port 80, and publishes it in Reeve: plugs and switches with their power readings, bulbs and light strips, garage door
openers, roller shutters, thermostats, and hubs with their radiator valves and sensors. The Meross cloud is never
contacted, and the device may stay paired with the Meross app.

One instance is one Meross device at one address. A hub is one instance and creates a device for itself and one for
each subdevice.

## Requirements

- The device's address must be reachable from every Reeve backend replica over HTTP, and should be fixed in the
  router, because the plugin does not search for the device.
- The device key: the key of the Meross account the device was paired with. It is not shown in the Meross app; read
  it with a tool that signs in to your account, or pair the device with a key of your own. A device paired without a
  key takes an empty one.
- A Reeve host with Reeve SDK 1.16.0 support.

## Installation

Install **Meross** from the plugin marketplace in Reeve, where the official index lists it, then add an instance
under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/meross`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `Host` | Text | yes | | IP address or host name of the device, with an optional port: `192.0.2.20`, `plug.example`, `192.0.2.20:8080`. |
| `Key` | Password | no | empty | The device key. |
| `PollIntervalSeconds` | Integer | no | `30` | How often the device is asked for its state. A value below 10 is raised to 10 with a warning. |
| `FriendlyName` | Text | no | `Meross <model>` | Initial name of the device. |

Invalid configuration makes the instance NotConfigured with a message naming the field; starting it never fails.
`Host` takes no scheme, path or user name. An IPv4 address must be four decimal numbers without leading zeros, so
`192.0.2.020` and `127.1` are refused.

## Permissions

| Permission | Why |
|---|---|
| `http.outbound` to `config:Host:host`, required | Every message to the device is an HTTP `POST` to `http://<Host>/config`. The instance reaches only the address in its own `Host` field. Without the permission the instance is NotConfigured and names it. |

## Devices and capabilities

The plugin reads what the device says about itself (`Appliance.System.All` and `Appliance.System.Ability`) and
creates devices from that, not from the model name. `<uuid>` is the device's own identifier in lower case.

| Meross device | Reeve device | `sourceId` | Capabilities |
|---|---|---|---|
| Plug or power strip (`mss1xx`–`mss4xx`, `mss6xx`, `mop`, or any switching device that meters power) | Outlet | `meross:<uuid>` | each socket on and off; with metering: power (W), voltage (V), current (A) and the energy used today (Wh) |
| Wall switch and other switching devices | Switch | `meross:<uuid>` | each channel on and off |
| Bulb, light strip, dimmer | Light | `meross:<uuid>` | on and off, and what the device offers of brightness (1–100 %), colour temperature (2700–6500 K) and colour |
| Garage door opener | Cover, class `garage` | `meross:<uuid>`, or `meross:<uuid>:door<n>` per door of an opener for several | open and close; position 0 or 100 |
| Roller shutter | Cover | `meross:<uuid>` | open, close, stop, position 0–100 %, moving |
| Thermostat (`mts200`) | Climate | `meross:<uuid>` | off and heat, target temperature, current temperature, running state, presets `comfort`, `sleep`, `eco` and `manual` |
| Hub (`msh300`) | Coordinator | `meross:<uuid>` | firmware version, address, number of paired subdevices |
| Radiator valve on a hub (`mts100`, `mts100v3`, `mts150`, `mts150p`) | Climate | `meross:<uuid>:<subdevice id>` | off and heat, target temperature, current temperature, running state, presets `manual`, `comfort`, `eco` and `away`, battery |
| Temperature and humidity sensor on a hub (`ms100`, `ms100f`) | Sensor | `meross:<uuid>:<subdevice id>` | temperature, humidity, battery |
| Door and window sensor on a hub (`ms200`) | Sensor | `meross:<uuid>:<subdevice id>` | contact open, battery |
| Smoke alarm on a hub (`gs559`) | Smoke detector | `meross:<uuid>:<subdevice id>` | smoke, alarm state, fault, muted, test, battery |

A device with one channel has channel 1. On a device with several, channel 0 switches all of them at once and is not
exposed; Reeve's channels 1 to n are the device's sockets 1 to n. A garage door that the opener has disabled is not
created. A subdevice that leaves the hub is removed from Reeve, and one that joins is announced on the next poll.

Setting a target temperature moves a thermostat or a valve to its manual mode, as the Meross app does. A thermostat
or valve that follows its weekly schedule reports no preset. The energy reading is the device's counter for the
current day and starts again at midnight on the device's clock.

A reading the device does not give is left without a value, never zero.

## Health

| State | When |
|---|---|
| NotConfigured | invalid configuration, or the `http.outbound` permission is not granted |
| Unknown | not started yet |
| Healthy | the device answers; or another replica polls it (`follower — another replica polls the device`) |
| Degraded | the device does not answer, with the reason; the device rejects the key; the device accepts only encrypted messages; the device offers nothing this plugin supports; or no answer for more than 3 poll intervals |

## Limits

- No real Meross device was available when this plugin was written. It is tested against recorded answers of real
  devices; see the [reference page](../../docs/reference/meross.md#verification).
- Local HTTP only. The plugin does not listen for the device's MQTT messages, so a change made at the device or in
  the Meross app appears on the next poll.
- A device that accepts only encrypted local messages (it lists `Appliance.Encrypt.ECDHE`) is refused.
- Not supported: diffusers (`mod100`), humidifiers (`msxh0`; only its light is created), fans, energy monitors
  (`em06`), presence sensors (`ms600`), the thermostats `mts960` and `mts300`, the sprinkler timers and the leak sensor
  on a hub, the power readings of a thermostat, light effects, child lock, schedules and the device's own settings.
- The device key is not fetched for you.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| Degraded: `The device rejected the device key …` | `Key` is not the key the device was paired with. The plugin asks again every 5 minutes. |
| Degraded: `The device at … could not be reached …` or `did not answer … in time` | The backend cannot reach the address. Check `Host`, the router's address reservation and any firewall between the backend and the device. Retries start at 5 s and back off to about 5 minutes. |
| Degraded: `The device accepts only encrypted local messages …` | The device's firmware requires encrypted HTTP, which the plugin does not speak. |
| Degraded: `The device type … offers no function this plugin supports.` | See Limits. |
| Degraded: `… text that is not complete JSON …` | The device cut its answer off. Report the device model. |
| A command fails with `… has not answered yet …` | The device has not been read since the instance started or since it last failed. Send the command again when the instance is Healthy. |

## How it works

The messages, the polling and the mapping are described in the [reference page](../../docs/reference/meross.md).
