# ONVIF Camera internals

Configuration, capabilities and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.Onvif/README.md).

## Connection model

The plugin speaks SOAP 1.2 over plain HTTP to one camera and holds one event subscription on it. A replica takes the
connection lease `onvif:<instanceId>` before its first request. A replica that is refused reports Healthy as a follower
and asks again every 15 to 22 seconds. The holder probes the lease every 10 seconds; when it is lost, it releases the
subscription and stops without marking any device offline.

While it holds the lease, separate loops describe the camera, read its events, follow a move and publish. A failure in
one does not stop the others. Everything learned in one hold of the lease is dropped at its end, so a new holder starts
from nothing.

A command or a resync that reaches a follower is handed to the holder and is not retried. The picture needs no lease:
`GetPlaneIngestAsync` and `GetMediaOriginAsync` ask the camera from any replica.

`src/Shared/Onvif/` holds the SOAP client, the sign-in, the XML reader and the pan and tilt messages. The RTSP Camera
plugin compiles the same files.

## Requests

| Rule | Value |
|---|---|
| Time limit | 10 seconds; an event pull its own hold plus 10 seconds |
| Answer | at most 2 MiB, no document type, no external entity, at most 64 levels deep; anything else counts as no usable answer |
| Element names | read by their local name, because vendors differ in namespaces and prefixes |

### Sign-in

With an account, every request except the clock read carries a WS-Security `UsernameToken` with a `PasswordDigest`.
Its creation time is the camera's clock: `GetSystemDateAndTime` is read without a sign-in before each description, and
the offset is added to the own clock. When the camera refuses a request, the clock is read again, and the request is
sent once more if the offset moved by more than 2 seconds. A clock more than 150 years off is not followed.

A camera that answers HTTP 401 with a digest challenge gets the request again with an HTTP digest (RFC 7616, MD5 or
SHA-256, `qop=auth` or none) next to the token, and later requests carry one from the start. A challenge that offers
only Basic is not answered, and neither is one that repeats the challenge just used without calling it stale. After two
refusals in a row the digest is dropped, and the next request asks for a new challenge. HTTP 401 and 403 and the fault
codes `NotAuthorized`, `FailedAuthentication` and `FailedCheck` count as a refused sign-in. Cameras refuse a right
password now and then, so the first refusal is a doubt and the next one in a row counts.

| Refused | After the first | After the next |
|---|---|---|
| the description while events arrive | the camera stays online and is asked again after a minute, or at once when the events break off | it stays online while events arrive, goes offline when it refuses them too or stops answering, and is asked again after 5 minutes |
| the description otherwise | the camera and its picture are held for a minute | both are held for 5 minutes |
| the picture | the picture is held for a minute | the picture is held for 5 minutes |
| the events | the description is asked for after 10 seconds, and the events once it is accepted | the same after 5 minutes |

A description that the camera accepts ends the first three.

### Addresses

The camera names its services, the subscription and the streams with full addresses. The plugin never connects to the
host in them.

| Address | What is used |
|---|---|
| Service, subscription, still | the typed host; the path and query of the camera; the typed port when the camera names the port of its own device service, otherwise the port it names |
| Stream | the typed host; port, path and query of the camera; an account inside the address is removed; only `rtsp` and `rtsps` |

A redirect that ends on another host is refused, and the host grant of the plugin does not reach one.

## Describing the camera

Once a minute, on a resync and after a failed command, the holder asks:

| Request | Used for |
|---|---|
| `GetServices`; `GetCapabilities` when it is refused or names no media, events or PTZ service | the service addresses |
| `GetProfiles` of Media2, or of Media when Media2 is absent, fails or lists none | the profiles |
| `GetDeviceInformation` | the name and the serial number |
| `GetNode`, `GetPresets`, `GetStatus` | pan, tilt, zoom, presets and the position |
| `GetRelayOutputs` | the relay outputs and their mode |

Only the service list and the sign-in to the media service decide whether the camera is online. Another part the camera
refuses, with a SOAP fault or with a bare HTTP 400, 404, 405, 500 or 501, is a part it does not have. A part that fails
in another way keeps its last answer, is named in the health, and is asked for again after 10 seconds, or with the next
description when the account may not read it.

Without `Profile`, the choice is the largest H.264 profile, then the largest with any encoder, and the lowest token
among equals. The chosen one is kept while the camera lists it, with `storage` also after a restart. Pan, tilt and
zoom use the chosen profile, or another of the same video source when the chosen one has no PTZ configuration.

### Identity

The first serial number an instance meets is its camera; one without a letter or a digit other than 0 does not count.
Only its letters and digits are compared, without case, and nothing else of the device information. A camera that
stops reporting the number is served and named in the health. With the `storage` permission a hash of it, the source
ids of the devices and the chosen profile are kept under `camera/<instanceId>`, and every description compares against
it, on a follower before it hands out a picture. Another number takes the camera offline and is checked again after 10
seconds. The action `replace-camera` deletes the hash and keeps the rest. Without `storage` both last until the
instance stops. A holder that cannot reach the camera reports the camera and the remembered devices offline with
unknown states; the camera itself also without `storage`. An entry that cannot be read is not written over, and what
cannot be saved lasts until the instance stops.

## Events

The holder reads `GetEventProperties` for the topics the camera can send, creates a pull point for 2 minutes, asks with
`SetSynchronizationPoint` for the current states, and pulls. A pull waits up to 20 seconds, or half the granted lifetime
when that is shorter. Two pulls start at least 500 milliseconds apart, even when the camera answers at once.

The remaining lifetime is the difference of the two times the camera sends, so its clock does not matter. With less than
half left, the subscription is renewed; one that the camera extends on every pull never is. Reference parameters of the
subscription are sent back as headers. When a pull fails, the subscription is released and created again: after 1 second
when it had worked for more than 10 seconds, otherwise after 10 seconds, and after 5 minutes when the camera refused the
sign-in for events twice in a row. After a refused sign-in it is released only when the camera has accepted a
description, before the new one is created. Stopping and losing the lease release the subscription within 3 seconds,
except a refused one, which is left to expire.

### Topics

Prefixes are removed before the comparison, so `tns1:` and vendor prefixes do not matter. An unlisted topic is ignored.

| Meaning | Topics |
|---|---|
| Motion | `VideoSource/MotionAlarm`, `RuleEngine/CellMotionDetector/Motion`, `RuleEngine/MotionRegionDetector/Motion`, `RuleEngine/FieldDetector/ObjectsInside`, `RuleEngine/MotionDetector/Detection`, `RuleEngine/PirMotionDetector/Detection`; TP-Link item `IsIntrusion` |
| Tamper | `RuleEngine/TamperDetector/Tamper`, `VideoSource/GlobalSceneChange/*Service`; TP-Link item `IsTamper` |
| Person | `RuleEngine/MyRuleDetector/PeopleDetect`, `UserAlarm/IVA/HumanShapeDetect`; TP-Link item `IsPeople` |
| Vehicle, animal | `RuleEngine/MyRuleDetector/VehicleDetect`, `…/DogCatDetect`; TP-Link items `IsVehicle`, `IsPet` |
| Face, package | `RuleEngine/MyRuleDetector/FaceDetect`, `RuleEngine/FaceDetector/Face`, `RuleEngine/MyRuleDetector/Package`; TP-Link items `IsPackageDeliver`, `IsPackagePickup` |
| Person, vehicle, animal, face | the class list `ClassTypes` of `RuleEngine/ObjectDetection/Object` |
| Doorbell | `RuleEngine/MyRuleDetector/Visitor`, `RuleEngine/RingDetector/Detection` |
| Line crossing | `RuleEngine/LineDetector/Crossed`; TP-Link item `IsLineCross` |
| Digital input, relay | `Device/Trigger/DigitalInput`, `Device/Trigger/Relay` |

The TP-Link topics are `RuleEngine/CellMotionDetector/` with `Intrusion`, `LineCross`, `People`, `Tamper` or
`TpSmartEvent`, `RuleEngine/LineCrossDetector/LineCross`, `RuleEngine/PeopleDetector/People` and
`RuleEngine/TPSmartEventDetector/TPSmartEvent`.

On a device with several video sources, an event of another source than the chosen profile's is ignored.

### Known and unknown

A state belongs to its topic, source and rule. Motion is on while any of them is on, off when at least one is known and
none is on, and unknown when none is known. A state is forgotten when the camera deletes it, sends a value that is
neither true nor false, or when the subscription ends.

After it subscribes, the plugin publishes nothing until a pull brings nothing new, three pulls have passed, or 15
seconds are over. By then the camera has repeated its states, so a new holder does not replace what the last one
published with "unknown". What the camera did not repeat by then is published as unknown.

While something is on, the plugin asks for the current states again about once a minute, so an end that was lost is made
up for. Motion or a detection that the camera has not confirmed for 5 minutes becomes unknown; inputs, relays and tamper
keep their state.

A detection is reported when its state turns on. What is already on when a subscription starts is no new detection. A
ring that the camera sends as a plain event, without a property operation, also counts when its own time is at least
10 seconds after the last one, except in the 13 seconds after a question for the states, when the repeat of a ring that
is still on is taken for the answer. A ring that an answer leaves out is over by the next question, and the next press
counts as a new one. The question waits 3 seconds, and a camera that twice gives no answer is not asked again on that
subscription. A state that the camera marks as `Initialized`, which is how it repeats one after a subscription, sets the
baseline when nothing was known before. When a subscription is replaced within a minute of the last answer to a pull, a
ring that was not on before counts as a press. At most 512 states and 32 inputs are kept, tokens are at most 64
characters, and more is ignored.

While events arrive, a camera that fails to tell its settings stays online with the last known ones, and the health says
so. An event that could not be delivered within 15 seconds is logged and dropped.

Events carry the time of receipt, which only the holder takes, because camera clocks are often wrong.

## Publishing

One loop publishes. It compares the description and state of each device with what it sent last and sends only the
difference. When the camera stops answering, each device gets a last state with motion, tamper and inputs unknown, and
then reads offline. A failure of the host is logged, shown in the health and tried again after 10 seconds.

## Commands

Every value of a command is checked before anything is sent.

| Key | Request |
|---|---|
| `camera.pan`, `camera.tilt`, `camera.zoom` | one `AbsoluteMove` in the generic spaces, clamped to the camera's range; an axis that is left out holds the reported position, or the target of the move that is under way |
| `camera.ptzPreset` | `GotoPreset`; refused together with a position |
| `switch.channels[0].isOn` | `SetRelayOutputState` |
| action `replace-camera` | none; see [Identity](#identity) |
| action `restart-camera` | `GetDeviceInformation` for the serial number, then `SystemReboot`, from the replica that got it; not sent to another camera, nor when the question for the serial number is not answered |

After a move the position is read every 500 milliseconds, at most 60 times, until the camera rests. A command the camera
refuses fails with its reason. One that was sent and not answered fails as possibly executed. Neither is repeated,
except after a refused sign-in as described above, when the camera ran nothing.

## Finding cameras

`DiscoverAsync` sends a WS-Discovery probe (April 2005 version, as ONVIF requires) for `NetworkVideoTransmitter` to
239.255.255.250:3702 from every IPv4 interface, twice, and listens for 3 seconds. An answer counts only when it relates
to the probe and names an address of the host it came from. The candidate's identifier is a hash of the camera's
endpoint reference, because that often holds the hardware address.
