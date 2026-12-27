# Broadlink

Controls a Broadlink device over the local network, without the manufacturer's cloud: the universal IR/RF remotes
of the RM family, the smart plugs and power strips of the SP, MP and BG families, and the A1 and A2 sensors. The
plugin talks to the device over UDP with Broadlink's encrypted LAN protocol and polls it.

One instance serves one device and creates one device in Reeve; three plugs are three instances.

## Requirements

- A Broadlink device that is already on your Wi-Fi, set up with the Broadlink app, and reachable over UDP port 80
  from every Reeve backend replica, since any replica may become the one that talks to it.
- A fixed IP address for the device. Reserve one on your router: the plugin does not search the network.
- The device must not be locked. In the Broadlink app, open the device's properties and turn **Lock device** off.
- A Reeve host with Reeve SDK 1.16.0 support.

## Installation

Install **Broadlink** from the plugin marketplace in Reeve, where the official index lists it, then add an instance
under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/broadlink`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `Host` | Text | yes | | The device's IPv4 address as four plain decimal numbers, such as `192.0.2.33`. A host name, an IPv6 address, a part with a leading zero, and an address that starts with 0 or with 224 and above are refused. |
| `PollIntervalSeconds` | Integer | no | 10 for A1 and A2, 60 for every other device | Poll period, at most 120. A value below 5 is raised to 5 with a warning; one above 120 is refused. |
| `Port` | Integer | no | `80` | The device's UDP port, 1–65535. Change it only behind NAT. |

Invalid configuration makes the instance NotConfigured with a message naming the field; starting it never fails.

## Permissions

| Permission | Required | Used for |
|---|---|---|
| `storage` | no | Keeping the codes a universal remote has learned, encrypted, and which device the instance served last. Without it a remote still sends raw codes, but learning is refused, and a device that is off while the plugin starts is not marked offline. |

The plugin opens a raw UDP socket, which is not subject to the host's outbound HTTP host list.

## Supported devices

The device tells the plugin its product id, and the plugin picks the family from it.

| Family | Models | Reeve device |
|---|---|---|
| SP2, SP3 | SP mini, SP mini 3, SP2, SP3, SP3-EU, SC1, MP2, Ankuoo NEO and the compatible Honeywell and URANT plugs | Outlet with one socket |
| SP2S, SP3S | SP2 (metering), SP mini+, SP3S-EU, SP3S-US, Ankuoo NEO PRO, Efergy Ego | Outlet with one socket and its power |
| SP4 | SP4L, SP4M, SP mini 3 (newer), MCB1, SCB1E, WS4, SP4D-US | Outlet with one socket |
| SP4B | SP4L-EU/AU/US, SP4M-US, MCB1, SCB1E, SCB2, BG AHC/U-01 | Outlet with one socket, and power, voltage, current and energy where the device measures them |
| MP1, MP1S | MP1-1K4S, MP1-1K3S2U | Outlet with four sockets; the MP1S adds power, voltage, current and energy |
| BG1 | BG Electrical BG800, BG900 | Outlet with two sockets |
| A1 | A1 e-Air | Sensor: temperature, humidity, and light, air quality and noise levels |
| A2 | A2 | Sensor: temperature, humidity, PM1, PM2.5, PM10 |
| RM | RM mini 3, RM pro, RM pro+, RM home, RM plus, RM Max, RM4 mini, RM4C mini, RM4S, RM4 TV mate, RM4 pro, RM4C pro, RM5 plus | Remote (see below) |

Not supported: the SP1 (it cannot report whether it is on), the LB1 and LB2 bulbs, the Hysen thermostats, the
LIFAair purifier, the BG Electrical EHC31 extension lead, covers, alarm kits and hubs. An instance pointed at one of them stays NotConfigured and names the
model.

## Devices and capabilities

The device's `sourceId` is `broadlink-<mac>`, with the MAC address in lower-case hex. Its initial name is the name
the device carries in the Broadlink app, or the manufacturer and model when it has none.

### Plugs and power strips

Each socket is a channel that can be switched: `outlet.channels[1].isOn`, and up to `[4]` on an MP1. Power, voltage,
current and energy are declared only once the device has reported them, so a plug without a meter shows none. An
SP4B also reports the current at which it cuts out, as the read-only property `broadlink.overload` in amperes.

### Sensors

The A1 reports temperature and humidity. Its light, air quality and noise readings are coarse levels, not
measurements, so they are the read-only properties `broadlink.light` (`dark`, `dim`, `normal`, `bright`),
`broadlink.air_quality` (`excellent`, `good`, `normal`, `bad`) and `broadlink.noise` (`quiet`, `normal`, `noisy`).

### Universal remotes

Reeve has no device type for a remote control, and a remote has no state of its own: it learns codes and sends
them. It appears as a sensor device that carries the remote's temperature and humidity where it has them (RM pro,
and an RM4 with its sensor cable), and two writable properties:

| Property | Value | What writing it does |
|---|---|---|
| `broadlink.send_command` | the name of a learned code | Transmits that code. The property lists the learned names as its allowed values. |
| `broadlink.send_code` | a Broadlink code in base64, with or without a `b64:` prefix | Transmits the code as it is. Codes learned with Home Assistant or the Broadlink tools work unchanged. A remote without a radio refuses a radio code: one whose first byte is `0xB0`–`0xBF` or `0xD0`–`0xDF`, or that has the header of an RM4 pro radio capture. |

Write them from the device's page in the operator surface, from a workflow with the **Set Raw Device Property**
block, or through `POST /api/devices/{id}/raw-properties`. Both properties read as empty: a remote does not know what
it sent last. To repeat a code or pause between codes, use the workflow's own loop and delay blocks.

#### Learning a code

Open the instance's action menu and choose **Learn a code**.

1. Enter a name of up to 64 letters, digits, spaces, dots, dashes and underscores, such as `tv.power`, and choose
   infrared or radio. A name that exists already is refused: delete the code first.
2. Infrared: point the original remote control at the Broadlink remote, press the button once, then continue.
3. Radio (RM pro and RM4 pro): with **Sweep**, press and hold the button, continue, then release it and press it
   once briefly. Many radio remotes send only short bursts and cannot be swept; choose 433.92 MHz or 315 MHz for
   them, and press the button once.

If nothing was heard, the step says so and listens again: press the button and continue. A remote keeps up to 200
codes. **Delete a learned code** in the same menu removes one.

Learned codes belong to the plugin instance. Deleting the instance and adding it again starts without them.

## Troubleshooting

| Health message | Meaning | What to do |
|---|---|---|
| `The device is locked…` | The device refuses to be controlled from the local network. | In the Broadlink app, open the device's properties and turn **Lock device** off. The plugin connects at its next attempt, within a minute and a half. |
| `The device at … cannot be reached or misbehaves: The device did not answer within 5 s.` | No answer over UDP. | Check that the device is powered, that the address is the device's, and that no firewall or VLAN boundary blocks UDP port 80 between the backend and the device. |
| `The device at … reports the product id 0x…, which this plugin does not know.` | A model newer than the plugin. | Report the product id and the model so it can be added. |
| `The device at … is a …, which this plugin does not support.` | A Broadlink device outside the supported families. | Nothing; see [Supported devices](#supported-devices). |
| `The system refuses to send to …` | The address is probably the broadcast address of a network. | Enter the address of the device itself. |
| `follower — another replica holds the device connection` | Normal on a host with several replicas. | Nothing. |

A command sent while the device is unreachable fails and says that nothing was sent. A command that the device does
not confirm ends in a timeout that says it may have been executed.

A command is also refused when a different Broadlink device answers at the configured address, which happens when the
router gives the address away. Correct the address of the instance, or reserve it on the router.

How the plugin works inside is in the [Broadlink internals](../../docs/reference/broadlink.md).
