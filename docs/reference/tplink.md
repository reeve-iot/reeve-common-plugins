# TP-Link internals

Configuration, supported devices and troubleshooting are in the
[plugin README](../../src/Reeve.Plugins.TpLink/README.md).

## Discovery

Every replica searches, because a search holds no connection. A search sends two probes three times, a second apart, to
the broadcast addresses of the replica's networks and to each listed address, and collects the answers until two seconds
after the last probe:

| Probe | Port | Answer |
|---|---|---|
| The Kasa request `{"system":{"get_sysinfo":{}}}`, enciphered as below | UDP 9999 | The device's description |
| A 16-byte header and `{"params":{"rsa_key":"<PEM>"}}` | UDP 20002 and 20004 | The same header and a JSON object with `mac`, `device_type`, `device_model` and `mgt_encrypt_schm` (`encrypt_type`, `http_port`, `lv`) |

The header holds the bytes `02 00 00 01`, the length of the JSON, the bytes `11 00`, a random number that the answer
repeats, and a CRC-32 of the whole packet, computed with the constant `5A6B7C8D` in the place of the checksum. An answer
with another number or a wrong checksum is ignored. The plugin takes the address from the sender of the answer, never
from its content.

The MAC address identifies a device. An answer that offers the KLAP login for it stands above every other: from then
on the device is served only after a KLAP login succeeded, and gets no command and reports no state over the old Kasa
protocol or the old Tapo login, even when it was served that way before. This ends when three searches in a row bring
no KLAP answer for it. A device that has once been served over KLAP keeps the rule, also after a restart or on another
replica when the `storage` permission is granted. Until the login succeeds the device is offline, and the health
report names the reason.

Up to eight different KLAP answers for one MAC address are tried side by side, and the first that signs in and names
that MAC address is used; with more, none is tried and the health report says so. An address whose login was refused
is left alone for 15 minutes, whatever port or model it announces, and at most eight new addresses are tried for one
device in that time. A device that is found at another address is moved there only when it does not answer at its old
one, so a stray answer cannot divert a device that is being served.

A search reads at most 2048 answers on the port of the KLAP devices, unreadable ones included. When that many arrive,
a KLAP answer may have been missed: no device without a login is taken from such a search, it does not count as one
without a KLAP answer, and the health report names it. Devices that are already served stay served.

A search runs at the start, every `ScanIntervalMinutes`, after a resync, and when a device goes offline, with at
least 30 s between two searches. An answer that cannot be read is skipped.

At most 128 devices are served. When all places are taken, a new device takes the place of one that has failed and was
never read successfully; those that lost a place wait behind the others. Answers left without a place are counted in the
health report.

## Connection model

Each device has a worker of its own, so a device that hangs or fails holds up no other. Only the replica that holds the
connection-ownership lease on the device's source id talks to it; the others ask for the lease every 30 s plus up to
15 s of jitter and publish nothing. On a single-replica host the plugin always connects.

The holder checks the lease before every poll and before every publication, and stops at once when the lease signals its
loss. It then waits like any follower, without marking the device offline. A command that reaches a follower is
forwarded to the holder and is not retried. A resync refreshes the devices of the replica it reaches.

## Protocols

| Device | Carrier | Login | Commands |
|---|---|---|---|
| Older Kasa | TCP 9999, one connection per request | none | Kasa |
| Newer Kasa (`device_type` `IOT.…`) | HTTP, KLAP | account | Kasa |
| Tapo and newest Kasa (`SMART.…`) | HTTP, KLAP | account | Tapo |
| Tapo with old firmware | HTTP, `securePassthrough` | account | Tapo |

**Kasa cipher.** Each byte is combined by XOR with the previous enciphered byte, starting with 171; over TCP a four-byte
length precedes the message. It has no key and no checksum, so a changed byte is noticed only when it breaks the JSON.

**KLAP.** `H` is SHA-256, `P` and `D` are 16 random bytes from the plugin and the device.

1. The account secret `A` is `H(SHA1(e-mail) + SHA1(password))`, or on older devices
   `MD5(MD5(e-mail) + MD5(password))`.
2. `POST /app/handshake1` with `P`. The device answers with `D`, the proof `H(P + D + A)` (older: `H(P + A)`) and the
   cookie `TP_SESSIONID`. The plugin compares the proof with both secrets, and with those of the e-mail address in lower
   case. When none fits the account is wrong, and the plugin stops here, before the device sees a failed login.
3. `POST /app/handshake2` with `H(D + P + A)` (older: `H(D + A)`).
4. With `K(x) = H(x + P + D + A)`: the key is the first 16 bytes of `K("lsk")`, the signing key the first 28 bytes of
   `K("ldk")`, the vector the first 12 bytes of `K("iv")`, and the last 4 bytes of `K("iv")` are a signed starting number.
5. `POST /app/request?seq=<number>`, the number one higher each time. The body is
   `H(signing key + number + ciphertext)` followed by the ciphertext: AES-128 in CBC mode under the vector and the
   number. The answer is built the same way with the same number.

An answer whose signature does not fit is refused. Proofs and signatures are compared in constant time.

**securePassthrough.** The plugin sends an RSA key and gets an AES-128 key and vector back, then sends `login_device` with
the base64 of the hex SHA-1 of the e-mail and the base64 of the password (`lv` 2: `password2`, the base64 of its hex
SHA-1), and adds the token it gets to the address of every later request. It is used only when `AllowOldTapoLogin` is on,
because nothing in it proves who holds the other end.

A device that no longer accepts the session is signed in to once more within the same request; a second refusal counts
as a failure.

## Commands

A command is carried out under the same lock as the polls:

1. The device is read, and the command refused when another MAC address answers.
2. The whole command is translated; a value the device does not take refuses all of it.
3. The messages are sent. When the session ended, steps 1 and 2 are repeated once, so a command never goes to a device
   that has not just named itself.
4. The device is read, without its meters, until it shows the requested state, up to six times half a second apart. Then
   it is read in full once and the state published.

| Canonical key | Kasa | Tapo |
|---|---|---|
| `outlet.channels[n].isOn`, `switch.channels[n].isOn` | `system.set_relay_state`, with `context.child_ids` on a strip | `set_device_info` with `device_on`, inside `control_child` on a strip |
| `light.*` on a dimmer | `smartlife.iot.dimmer.set_brightness`, then `system.set_relay_state` | `set_device_info` |
| `light.*` on a lamp | `transition_light_state`, or `set_light_state` on a light strip | `set_device_info` with `brightness`, `hue`, `saturation`, `color_temp` |

A colour is sent as hue and saturation with colour temperature 0. The brightness stays as it is unless the command
names it.

## State mapping

| Reading | Kasa | Tapo |
|---|---|---|
| Socket number | the last two digits of the child id, plus 1 | `position` |
| Power, voltage, current | `emeter.get_realtime` in thousandths, or in whole units on old firmware | `get_emeter_data` in thousandths; without it only `current_power` of `get_energy_usage`, in mW |
| Energy | `total_wh`, or `total` in kWh | `today_energy` of `get_energy_usage`, in Wh |
| Colour temperature range | by model, 2700–6500 K for an unknown one | `color_temp_range`, or 2500–6500 K |
| Shade of a lamp that is off | `dft_on_state` | as reported |

A sum over the sockets of a strip is absent while one socket's reading is. States carry the time they were received,
which is safe because only the lease holder reads, and no reported keys.

## Failure handling

| Event | Behaviour |
|---|---|
| No answer within 10 s, a refused connection, or a damaged answer | Nothing is published; next attempt after 5 s |
| The same twice in a row | Device offline, lease released, new search; the pauses double up to 5 minutes |
| Wrong account, unsupported login, unsupported device, missing account | Device offline at once, next attempt after 15 minutes, or when the device is found with another address or login |
| A command while the device is offline | Refused with the reason, without contacting the device |
| The device refuses a command | Reported as not carried out |
| No confirmation, or the connection fails after a message went out | `TimeoutException`: it may have been carried out |
| The device accepts a command but does not show it | `TimeoutException` |
| Device off while a replica starts or takes over | Marked offline when it was served before, which the `storage` permission makes known |

## Simulator

`tests/Reeve.Plugins.TpLink.Simulator` plays the device side of all four protocols and shares no code with the plugin. The
tests run the plugin against it on loopback addresses. Run on its own, it serves devices to other clients at the standard
ports:

```bash
dotnet run --project tests/Reeve.Plugins.TpLink.Simulator -c Release -- hs300@127.0.0.11 p110@127.0.0.12
```

Without arguments it lists the kinds. Port 80 needs the right to bind a low port.
