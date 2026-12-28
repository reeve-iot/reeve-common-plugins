# Frigate detections

Adds the object detections, number plates and sounds that your own [Frigate](https://frigate.video) sees
on a camera to a camera Reeve already has, and optionally Frigate's motion. The plugin reads Frigate's MQTT
messages from your broker. It runs no Frigate, deploys nothing and creates no device: events are reported
onto the existing camera, whichever plugin owns it, and that camera keeps serving its own picture.

One instance follows one Frigate camera.

## Requirements

- A Reeve host with Reeve SDK 1.16.0 support, with the camera already added.
- A Frigate that publishes to an MQTT broker the Reeve backend can reach. A loopback address such
  as `localhost` names the backend replica itself.
- For sounds: the Frigate camera's stream has the `audio` role, with the sounds you want under `listen`.
- For motion: Frigate's `motion.mqtt_off_delay` set to about 5 seconds (Frigate's default is 30).

## Installation

Install **Frigate detections** from the plugin marketplace in Reeve, where the official index lists it,
then add an instance under Integrations. The release artifact is
`ghcr.io/reeve-iot/reeve-common-plugins/frigate-events`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `CameraDeviceId` | Text | yes | — | The Reeve id of the camera the detections belong to; open the camera in Reeve and copy the id from the end of its address |
| `MqttHost` | Text | yes | — | The broker's bare host name or IP address, with no scheme, port or path |
| `FrigateCameraName` | Text | yes | — | The camera's key in Frigate's configuration, e.g. `terrace`; it cannot contain `/`, `+` or `#` |
| `MqttPort` | Text | no | `1883` | Broker port, 1–65535; 8883 is usual with TLS |
| `MqttUsername` | Text | no | empty | The broker account, if the broker requires one |
| `MqttPassword` | Password | no | empty | The broker password; stored as a secret |
| `MqttUseTls` | Boolean | no | `false` | Connect with TLS; the broker's certificate is checked against the backend's trust store |
| `UseMqtt5` | Boolean | no | `false` | Speak MQTT 5 instead of 3.1.1, for a broker that accepts only version 5 |
| `TopicPrefix` | Text | no | `frigate` | Frigate's MQTT topic prefix; it cannot contain `+` or `#` |
| `SoundDetection` | Boolean | no | `false` | Also report sounds |
| `ReportMotion` | Boolean | no | `false` | Also report Frigate's motion |

An invalid configuration makes the instance NotConfigured, with a message naming each field at fault: a
missing or malformed camera id, a missing `MqttHost` or `FrigateCameraName`, a host with a scheme, port or
path, a port out of range, or a switch that is not `true` or `false`.

## Permissions

| Permission | Required | Used for |
|---|---|---|
| `devices.events.write` | yes | Reporting events onto the camera, for devices of type `Camera` only |
| `devices.read` | no | Checking at start that the id names a camera, and naming it in the log |

## What reaches the camera

| Event | Frigate topic | Detail |
|---|---|---|
| `camera.objectDetected` | `<prefix>/events` | The label, the zone (first current zone, else first entered zone), the confidence and Frigate's tracked-object id |
| `camera.plateRecognized` | the same message, when it carries `recognized_license_plate` | The plate and its score, the vehicle's label and zone, and the vehicle's tracked-object id |
| `camera.soundDetected` | `<prefix>/<camera>/audio/<label>` | The sound label, once each time it turns `ON` |
| `camera.listening` | `<prefix>/<camera>/audio/dBFS`, with `SoundDetection` on | Frigate hears the camera, see below |
| `camera.motionDetected` | `<prefix>/<camera>/motion`, with `ReportMotion` on | A heartbeat, see below |

An object is reported once, on the first message Frigate publishes about it, also across a failover between
replicas; messages flagged `false_positive` are skipped. A plate is reported once per object and plate, so a
corrected reading of the same vehicle is reported and a repeat is not. Object and plate events carry Frigate's
tracked-object id as the event id, which automations read as `${trigger.eventId}`; a sound carries none.

With `SoundDetection` on, the plugin publishes `ON` to `<prefix>/<camera>/audio/set` to switch Frigate's
audio detection on for the camera. With `ReportMotion` on, it publishes an empty message to
`<prefix>/onConnect` to ask for the camera's current activity (see below). It writes nothing else to Frigate.

### Listening

The baby monitor needs to know that somebody listens to the camera, so `SoundDetection` must be on for a camera it
watches. Frigate publishes the sound level about once a second while audio arrives from the stream. As long as it
does, the plugin sends `camera.listening` every 5 seconds, once for each sound going on now with its label, or once
without a label. When the levels stop, the reports stop, and after 20 seconds the baby monitor shows that nobody
hears the camera. Reeve does not store these reports and shows them nowhere else.

A sound goes on until Frigate turns it `OFF`, which it does `max_not_heard` seconds after it last heard it (Frigate's
default is 30). Set `audio.max_not_heard` to 3 to 5 for a baby monitor.

### Motion

With `ReportMotion` on, the plugin sends `camera.motionDetected` when Frigate's `motion` topic turns `ON`
and again every 2 seconds until it ends. Reeve ends the motion stretch 6 seconds after the last heartbeat
from any source and publishes `camera.motionStarted` and `camera.motionStopped` itself. Reeve also masks
motion during and after a pan, tilt or zoom move, so the plugin has no debounce of its own.

The heartbeat stops on any of these:

- `motion` or `motion/state` (Frigate's motion-detection switch) turning `OFF`;
- `<prefix>/available` carrying anything but `online`;
- `enabled/state` turning `OFF`;
- the broker connection being down at a 2-second tick, or a detected broker reconnect;
- the instance stopping.

While a replica does not hold the right to report, its heartbeats are not reported.

After a reconnect, or when a replica takes over reporting, the plugin asks Frigate for its current camera
activity (`<prefix>/onConnect`), and restarts the heartbeat only if Frigate answers that the camera is
moving. Motion that spans a broker reconnect therefore ends there and resumes on fresh evidence.

With `mqtt_off_delay` at 5 seconds, Reeve's motion ends 4 to 6 seconds after Frigate's `OFF`. A Frigate
motion mask silences this signal; object masks and zones do not, because they act on detections.

## Health

| State | When |
|---|---|
| NotConfigured | The configuration is invalid; the message lists every problem |
| Degraded | The id names no camera visible to the plugin, or a device that is not a camera |
| Degraded | Reeve refused an event or the motion heartbeat for the camera |
| Degraded | `Nothing is arriving from Frigate: …`: the plugin could not build its MQTT client at start; nothing is reported until the instance is restarted |
| Degraded | `SoundDetection` is on but Frigate reports audio detection off for the camera |
| Degraded | `Connected to <host>:<port>, but nothing has arrived from Frigate yet …`: no message has arrived, not even Frigate's retained status. Frigate is not running, or it publishes under another prefix |
| Degraded | `The MQTT broker <host>:<port> does not accept MQTT …`, with the way to set `UseMqtt5` |
| Degraded | `Connected to <host>:<port>, but the broker refuses <n> subscription(s) …`: the broker does not let the account read the topics |
| Degraded | `Connecting to MQTT broker <host>:<port>.` while the connection is down or cannot be established |
| Degraded | `The MQTT broker <host>:<port> refuses the login. Check the user name and password.` |
| Degraded | Frigate reports itself offline |
| Healthy | Messages arrive and the camera takes the reports |

A broker or Frigate outage shows on this instance's health, not on the camera, which keeps working.

## Limits

- The plugin offers no commands. Frigate's motion-detection switch and threshold are not exposed.
- Motion reaches the camera as heartbeats, never as device state.
- Events are only as trustworthy as access to the broker. An event whose id, camera or label is longer than
  128 characters is dropped, a longer plate is not read, and at most 32 zones are read. At most 64 sounds are
  tracked as sounding at once; a further sound makes the plugin forget the one that started longest ago, and a
  sound label longer than 64 characters is ignored.
- Reeve does not serve Frigate's snapshots or clips for these events: the camera's media routes ask the
  plugin that owns the camera, which knows nothing about Frigate's ids.
- After a broker reconnect or a Frigate restart, a sound that was already going on is named again only after it ended
  and started again, because its end may have been lost.
- A microphone that delivers silence still counts as heard.
- A broker that keeps no retained `<prefix>/available` message, combined with an outage shorter than the
  2-second tick, or a broker that drops QoS 0 messages, can leave a heartbeat running until Frigate's next
  `OFF`.

## Troubleshooting

| Symptom | Fix |
|---|---|
| `Connecting to MQTT broker …` that does not clear | Check that the backend reaches `MqttHost:MqttPort` and that the TLS setting matches the broker; the backend log shows failed connect attempts. |
| `The MQTT broker … refuses the login. …` | Correct `MqttUsername` and `MqttPassword`. |
| `The MQTT broker … does not accept MQTT …` | Switch `UseMqtt5` as the message says. |
| `… but the broker refuses <n> subscription(s) …` | Let the broker's user read the topics the backend log names. |
| `… but nothing has arrived from Frigate yet` | Check that Frigate runs and publishes to this broker, and that `TopicPrefix` matches Frigate's `mqtt.topic_prefix`. |
| Healthy, but no detections for the camera | `FrigateCameraName` must match the camera's key in Frigate exactly. |
| Motion lasts about 30 seconds too long | Set `motion.mqtt_off_delay` to about 5 in Frigate. |
| No sounds | Give the stream the `audio` role in Frigate and list the sounds under `listen`; the health message says when Frigate reports audio detection off. |
| The baby monitor shows that nobody hears the camera | Turn on `SoundDetection`, then check in Frigate that the camera's stream has the `audio` role and that its log shows no audio errors. |
| The id is rejected | The camera id looks like `0f8fad5b-d9cb-469f-a165-70867728950e`, not a name. |

## How it works

The replica model, the motion heartbeat and the deduplication rules are described in the
[reference page](../../docs/reference/frigate-events.md).
