# Frigate detections internals

Configuration, events and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.FrigateEvents/README.md).

## Reporting onto a device it does not own

The plugin owns no device. It reports through `devices.events.write`, which addresses the camera's logical
device: the host checks that the plugin may report on a device of type `Camera`, and the camera's own
plugin is neither consulted nor told.

## Connection model

Every replica opens its own broker session with the plugin's own MQTT client, which handles reconnects and
resubscription ([MQTT plugins](../architecture/mqtt-plugins.md#the-plugin-owns-the-connection)). The subscriptions use
`Broadcast` consumption, so every replica receives every message and keeps its own copy of Frigate's state
for its health report. Only the replica holding the instance's connection-ownership lease on `events`
reports, or one detection would land on the camera once per replica.

The lease is taken on the first report and probed before every report; a probe that throws counts as lost,
and the replica releases the lease and tries to take it again. A replica that takes the lease asks Frigate
for its camera activity, so it can pick up motion already in progress. Stop releases the lease.

The plugin subscribes, at QoS 1, to `<prefix>/events`, `<prefix>/available`, and the camera's `motion`,
`motion/state`, `motion_threshold/state` and `detect/state`; with sounds on also `audio/+`, and with motion
on also `<prefix>/camera_activity` and the camera's `enabled/state`. On Stop it unsubscribes them and
disposes the connection it created.

The host's `ConnectAsync` returns once the session has started, not once it is connected, so the audio
switch request and the motion activity request are owed until the first inbound message proves the link
live. A connected but silent session looks the same as a healthy one, which is why health reports
"nothing has arrived from Frigate yet" until a message does: Frigate keeps `<prefix>/available` retained,
so a working link delivers it at once.

## Detections

- Frigate republishes a tracked object on every improvement, so only the first message about an object id is a
  detection. The seen set holds the last 64 ids. Every replica fills its own set, including those that do not
  report, so after a failover the new reporter does not report an object again. A message about another camera, with
  no label or flagged `false_positive` is skipped.
- Plates are keyed on object id and plate text, in a set of their own: the plate reader often answers
  several updates in, by which time the object's id is already consumed, and a corrected reading must still
  be reported.
- A key is claimed only for a message that projects to an event, and released again if the report throws.
- Confidence is taken from `score`, else `top_score`, and dropped outside 0–1.
- Object and plate events pass Frigate's `after.frame_time` as `observedAtUtc`, so every replica derives the
  same automation dedup key and a corrected plate (same vehicle id, later frame) starts its own automation
  run; see [plugin conventions](../architecture/plugin-conventions.md). A message without a readable
  `frame_time` passes none, and the event's own time is always its receipt time.
- Audio labels are state topics, so a sound is the edge from `OFF` to `ON`, tracked per label (up to 64 at
  once). The suffixes `state`, `set`, `all`, `dBFS`, `rms` and `transcription` are Frigate's own audio
  topics, not labels. Audio detection is a runtime switch in Frigate, so the plugin publishes `ON` to
  `audio/set` once the link is up. If Frigate still reports `audio/state` `OFF`, its configuration disables
  audio for the camera.

## Listening reports

`audio/dBFS` is the evidence that audio arrives: Frigate publishes it for every chunk it analyses, about once a
second, and stops when the stream delivers none or audio detection is off. The plugin has no timer for this. A level
message that comes `CameraListeningReporting.RepeatEvery` (5 s) or more after the last report sends the next one, so
the reports stop by themselves with the levels.

Each report names the labels that are `ON` at that moment. Frigate does not retain a label's `OFF`, so a reconnect,
recognised by a second `online` on `<prefix>/available`, clears them all: a label whose `OFF` was lost would
otherwise be reported as going on forever.

## Motion heartbeat

The heartbeat repeats every `CameraMotionReporting.RepeatEvery` (2 s); the host ends the stretch
`CameraMotionReporting.Hold` (6 s) after the last heartbeat from any source.

Frigate publishes motion `OFF` once, at QoS 0 and not retained, and can stop processing motion without
publishing it, so the heartbeat ends on every signal listed in the README. An `OFF` can only be lost across
a break of the session that delivered the `ON`, so a detected reconnect ends every heartbeat of the camera.
The host gives no reconnect event; a reconnect is recognised by a second `online` on `<prefix>/available`
(Frigate's retained status is replayed on every resubscription, and Frigate publishes it again on restart),
or by the first message after a tick found the link down.

After a reconnect the plugin publishes `<prefix>/onConnect` and asks twice more, 4 and 8 seconds later.
Frigate answers on `<prefix>/camera_activity`, and only a JSON `true` in the camera's `motion` field starts
the heartbeat; the answer never stops it, because that field follows the last frame while Frigate's own
`OFF` waits out `mqtt_off_delay`. The same request is made when a replica takes the lease and when a camera
comes back after `enabled/state` went `OFF`. A `camera_activity` that Frigate publishes unasked (it does
so whenever a Frigate web client connects) can start motion too, and never ends it. Nothing asks while a
stretch runs on an unbroken session, so long motion keeps beating.

A lease handover slower than the 6-second hold yields one extra motion stretch.
