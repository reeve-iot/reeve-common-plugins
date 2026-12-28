# HomeKit Device internals

Configuration, pairing, devices and troubleshooting are in the
[plugin README](../../src/Reeve.Plugins.HomeKitController/README.md).

## Connection model

Only one replica connects to the accessory for an instance: the one holding the connection-ownership lease on the
`Host` value as written in the configuration. The other replicas retry the acquire every 15 s plus up to 7.5 s of
jitter and report Healthy. On a single-replica host the plugin always connects.

The holder loads the pairing from object storage. Without one it waits, checking storage every 15 s and at once
when the Pair action ran on the same replica. With one it resolves the port, connects, verifies the pairing,
reads the attribute database, announces the devices, subscribes to every characteristic that notifies, reads
every mapped characteristic once and publishes every device.

From then on the accessory's events update single devices, and a poll every `PollIntervalSeconds` reads every mapped
characteristic again. The poll is the connection's liveness check and catches changes the accessory did not announce.
It publishes only the devices whose values changed. A characteristic whose event subscription the accessory refused is
logged once, read by the poll, and subscribed again after every poll. A device with a characteristic that the
accessory answers with status -70402, which a bridge does for a device it cannot reach, is reported unavailable until
a read succeeds again. The lease is watched through its lost signal and probed every 15 s; a probe that throws counts
as lost. Losing the lease closes the connection without marking the devices offline, since the new holder publishes
them.

A closed connection, a request that is cancelled or not answered within 10 s, or a protocol error closes the
connection, marks every device unavailable and reconnects with exponential backoff from 5 s to 5 min, plus up to 50 %
jitter. The lease is released while waiting, so another replica may take the accessory. The attribute database is read
again on every connection: a device whose description changed is announced again, and one that is gone is removed.

An accessory that answers pair-verify with an authentication error, or cannot sign with the paired key, makes the
instance Unhealthy. The stored keys are kept and the connection is tried again every two minutes, because an accessory
that was reset and an unpaired one that took over the address answer alike. An accessory that names another identity
is a stranger at the address: nothing is written to it, the instance is Degraded, and the message asks to correct the
address and keep the pairing.

The last pairing message makes the accessory store the controller's key. The plugin therefore stores that key first,
marked as unconfirmed, and from then on finishes the exchange even when the dialog is closed. A refusal deletes the
key again. When the answer is lost, the key stays, with the identifier the accessory
announced over mDNS if the port was looked up. The instance opens no connection with it, and Unpair uses it to withdraw
the pairing. The accessory's long-term key was never learned, so its signature cannot be checked: only the pairing's
own accessory accepts the controller's key. When what answers rejects that key, Unpair deletes it only if the accessory
names the kept identifier; otherwise it could be a stranger, and the key stays until Forget is ticked. An
accessory that is still storing the pairing when Unpair runs rejects the key too, and then needs a reset; HAP-python and
HAP-NodeJS store the pairing before they answer.

The Pair and Unpair actions open a short connection of their own from the replica the action runs on. They do not need
the lease: an unpaired holder keeps no connection, and an accessory accepts several connections of one controller. The
holder reads the stored pairing again every 15 s, so an unpair on another replica ends its connection and removes the
devices. The pairing is stored per instance, because object storage is shared by every instance of a plugin type.

When a running instance is deleted, the plugin closes its connection, removes the pairing from the accessory over a new
one and deletes the stored keys. A Pair action that has not sent its key yet is stopped; one that has is waited for, and
its pairing is removed like any other. No Pair action starts after that. A failure is logged with its reason and does not
stop the deletion.

An accessory that has signed with the paired key and then refuses the controller's no longer holds the pairing, so
Unpair and the deletion take it as removed. When the accessory refuses the removal or its answer is lost, the plugin
checks once whether it does so. An accessory without any controller left refuses before it signs, which proves nothing, so
the keys stay and Unpair needs Forget. A deletion that fails reads the stored pairing again: if another call has deleted it
meanwhile, the pairing counts as removed.

Commands are written with one request for all values of the command and applied to the published state at once,
because an accessory does not send an event to the controller that wrote the value. A refused write fails the command,
and the written characteristics are read back, because the accessory may have taken some of them. A write whose answer
is lost fails with a message that it may have been executed. An answer that arrived counts even when the accessory
closes the connection right after it. A replica without the connection forwards the command to the holder.

## Protocol

The plugin implements the controller side of the HomeKit Accessory Protocol over IP:

| Step | What happens |
|---|---|
| Pair setup | Method 0, or 1 when the accessory announces an authentication coprocessor. SRP-6a with the 3072-bit group and SHA-512 proves the setup code to both sides. The controller's new Ed25519 key and the accessory's are exchanged under a ChaCha20-Poly1305 key derived from the SRP session, each signed over a value derived with HKDF-SHA512. |
| Pair verify | An X25519 exchange per connection. Each side signs both ephemeral keys and its identifier with its long-term key. The accessory's signature is checked against the key stored at pairing. |
| Session | HTTP/1.1 in frames of at most 1024 bytes, each sealed with ChaCha20-Poly1305 under a per-direction key and a counter nonce, with the frame length as associated data. |
| Requests | `GET /accessories`, `GET /characteristics?id=…`, `PUT /characteristics` for writes and event subscriptions, `POST /pairings` to remove the pairing. Characteristics are read and subscribed in batches of 64. |
| Events | `EVENT/1.0` messages on the same connection, told apart from responses by their status line. |

Responses are read with caps: 16 KiB of header and 8 MiB of body, with `Content-Length` or chunked encoding. A
frame that fails its authentication check, a counter that does not match or anything that is not HTTP ends the
connection.

Ed25519 and X25519 come from BouncyCastle.Cryptography; SRP, HKDF, ChaCha20-Poly1305 and SHA-512 use .NET. The SRP
client is checked against an exchange computed with aiohomekit for the same inputs. Implementations disagree on
whether a leading zero byte of the client's public key and of the shared secret is hashed, so the client draws another
private key until neither has one, at most 32 times. An accessory key that would force the shared secret to 0, 1 or
its negative is refused. A leading zero byte in the accessory's own public key, about one exchange in 256, is hashed
at full length; if the accessory rejects that, a second attempt succeeds. The coprocessor's certificate is not
checked, as in Home Assistant.

The setup code never appears in a log line, an exception message or a health report, and is not stored. The
pairing keys are stored with the sensitive flag and never logged.

## State mapping

One table per device type maps characteristics to canonical state and canonical commands to characteristic
writes; the tables are ported from Home Assistant's `homekit_controller` integration.

- A reading the accessory did not return stays absent. A device whose defining value (a light's or fan's power, a
  lock's state) was never read publishes no state.
- A value written to a characteristic is fitted to it first: clamped to its minimum and maximum, rounded to its step,
  and sent as a boolean where the characteristic is one.
- A brightness, colour or colour temperature command also turns the lamp on, unless the command sets the power itself.
  Brightness 0 turns the lamp off; together with power on it is written as 1, because some lamps treat 0 as full
  brightness.
- Heating and cooling setpoints are written alone. The target temperature stays as it is.
- Colour temperature is converted between kelvin and mireds, and the declared range is the lamp's own.
- A fan's speed is scaled between the characteristic's range and 0–100 %. Speed 0 is written as power off.
- Tilt is converted between the characteristic's angle range and 0–100 %. A range of −90° to 0° is read from its
  closed end.
- A lock whose target differs from its current state reports locking or unlocking.
- A thermostat offers only the modes the accessory lists as valid values, and one whose target mode is off reports
  idle, because some report heating while off.
- A command names every value before anything is written. A capability the device lacks, a token without a wire value
  or a characteristic that cannot be written refuses the whole command.

## Tests

The unit tests cover the codecs, the SRP exchange, the mapping tables and the plugin's connection handling against
in-process fakes, and pairing and sessions against a scripted accessory that can forge each proof.
`tests/Reeve.Plugins.HomeKitController.IntegrationTests.Docker` runs the plugin, loaded through the SDK test harness,
against a HomeKit bridge built on HAP-python in a container. That simulator is an independent implementation of the
accessory side and shares no code with the plugin. One test finds the simulator's port over mDNS.
