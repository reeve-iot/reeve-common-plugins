# Midea test vectors

The Midea protocol tests run against bytes captured from a real air conditioner, with a synthetic device identity.
The tests fail, rather than skip, when a vector file is missing.

## `golden-vectors.json`

| Key | Contents | Why it is safe to publish |
|---|---|---|
| `plaintext_frame` | Plain application frames: the requests and their replies | They carry no secrets |
| `packet_5a5a` | Complete packets, encrypted under the protocol's fixed, published key | The key is a protocol constant |
| `envelope_8370` | Session envelopes, published as captured | They are encrypted with a session key that is not included, so they cannot be decrypted |
| `state_payload` | State payloads, with the fields decoded independently at capture time | They carry no secrets |
| `discovery_probe` | The discovery probe | It is a public protocol constant |
| `discovery_reply` | The unit's discovery reply | Its identity is replaced, see below |

The state payloads decode to what the unit reported at the moment of capture, and a write shows as a before and after
pair on the target temperature.

## The device identity is synthetic

The device id, serial number, SSID, IP address and hardware address are replaced with synthetic values of the same
shape. A device id is not a credential on its own, but together with the public service account it is enough to
fetch the unit's token and key from the vendor cloud, and that pair cannot be revoked.

The device id lives in the packet header, so every packet's encrypted body is the captured one, byte for byte. In
the discovery reply the replacement is made inside the same layout and re-encrypted with the protocol's public key.
The packet signatures were recomputed after the replacement, so they are not the device's own.

## What is not here

Handshake frames are left out: a handshake request carries the unit's token in clear text, and the reply together
with the session key would expose the key. Session-key derivation is tested with a synthetic vector instead. A variant
against a real handshake runs only when `MIDEA_TEST_TOKEN`, `MIDEA_TEST_KEY` and `MIDEA_TEST_HANDSHAKE_REPLY` are set.

A unit's token and key survive a new SSID, password and address, and no re-pairing invalidates them. Never commit
them in any form.

## `cloud-vectors.json`

Request signatures, password encryption and UDP-id derivation for the vendor cloud, computed by an independent
implementation of the published algorithm from synthetic inputs (example accounts, fixed timestamps). It holds no
real account or device data.
