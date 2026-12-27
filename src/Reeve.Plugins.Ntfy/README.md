# ntfy

Publishes Reeve notifications to one [ntfy](https://ntfy.sh) topic, on ntfy.sh or your own server. An instance
reaches the topic four ways:

- as a notification sink: the *Send Notification* block, scripts and the instance's **Send test** button deliver to
  the topic;
- as a sink selected in Reeve's alert delivery settings;
- through the `Ntfy.Publish` workflow block, which exposes ntfy's own fields;
- by forwarding Reeve's warning, error and critical system alerts itself (*Forward system alerts*).

Title and message may carry any UTF-8 text.

## Requirements

- A Reeve host with Reeve SDK 1.14.1 support.
- An ntfy server that accepts publishes to the topic, anonymously or with an access token or a username and
  password.

## Installation

Install **ntfy** from the plugin marketplace in Reeve, where the official index lists it, then add an instance under
Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/ntfy`.

Installing, updating or re-granting the plugin swaps the `Ntfy.Publish` block and alert forwarding in place. If
Reeve reports *Requires restart*, they could not be swapped; restart the backend. The notification sink works at
once.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `ServerUrl` | Text | no | `https://ntfy.sh` | An absolute `http` or `https` URL with no credentials, query or fragment. A sub-path is kept. |
| `Topic` | Text | yes | | Letters, digits, `-` and `_`, at most 64 characters. On ntfy.sh anyone who knows the topic can read it, so pick one that is hard to guess. |
| `AccessToken` | Password, sensitive | no | | An ntfy access token, sent as `Authorization: Bearer`. One word, with no spaces or line breaks. |
| `Username` | Text | no | | Used with `Password` as Basic auth when no token is given. Must not contain `:`. |
| `Password` | Password, sensitive | no | | Must not begin or end with a space, because Reeve stores values trimmed. |
| `ForwardSystemAlerts` | Boolean | no | `true` | Whether this instance publishes system alerts itself. |

Use either a token or a username and password, not both. With no credential the plugin publishes anonymously, which
only a server that allows anonymous writes accepts. The form does not mark `Topic` as required, but the plugin
refuses a configuration without one. An invalid configuration leaves the instance NotConfigured with a message
naming the problem. Sensitive fields are stored encrypted.

### Setting up and editing

Saving the setup form publishes one real message to the topic, at priority 1 (no sound, no vibration). It is the
only reliable check of write access: ntfy's `GET /{topic}/auth` tests read access. A refusal keeps you on the form
with the server's answer. The check runs with the permissions the plugin requests, so it cannot prove the
operator's grant. Use **Send test** once the instance is saved.

In *Edit configuration*, a blank field keeps its saved value:

| On an edit you | Result |
|---|---|
| leave a field blank | the saved value stays |
| enter a new token | it is tested against the saved server and topic (or the ones you typed), and any username and password are cleared |
| enter a new password | it is tested with the saved username (or the one you typed), and any token is cleared |
| enter only a new username | refused: enter the password with it |
| enter a different server and no credential | the saved credential is cleared, never sent to the new server, and the new server is tested anonymously |
| enter no credential and keep the server | saved without a test message, since the saved credential cannot be read back; use **Send test** |

*Forward system alerts* always shows ticked in *Edit configuration*; untick it again to keep alerts off.

To switch to anonymous publishing on the same server, clear the credential in the instance card's plain **Edit**
form. That form saves without the check. It also accepts combinations the setup form refuses, such as both a token
and a password, or no topic; the instance then reports NotConfigured until they are fixed.

## Permissions

| Permission | Why |
|---|---|
| `http.outbound`, any host | The server is your choice, and the workflow block and alert forwarding reach it without an instance's configuration. |
| `settings` | The workflow block reads its instance's configuration, and alert forwarding reads each instance's *Forward system alerts*. Without it, alerts are forwarded to every instance. |

A server on your private network (RFC 1918 or unique-local addresses) is reachable without extra setup. Loopback,
link-local, cloud-metadata and other non-public, non-LAN addresses are refused unless the operator allowlists the
address in the backend, so a server on the Reeve host's own `localhost` is not reachable by default.

## Levels and priorities

| Sink level | Alert severity | ntfy priority | Tag |
|---|---|---|---|
| `info` | | 3 (default) | `information_source` |
| `warning` | Warning | 4 (high) | `warning` |
| `error`, `critical` | Error, Critical | 5 (urgent) | `rotating_light` |
| anything else | | 3 | none |

Info alerts are not forwarded. An alert severity the plugin does not recognise is published at 4 with `warning`. A
forwarded alert has the alert code as its title and its fix hint appended to the message.

An instance that is selected for alert delivery and also has *Forward system alerts* on receives a plugin issue
twice, once from each path. Untick *Forward system alerts* on an instance you select for alert delivery.

## The `Ntfy.Publish` block

| Input | Required | Meaning |
|---|---|---|
| `InstanceId` | yes | The ntfy instance to publish through. |
| `Message` | yes | The message body. |
| `Title` | no | Shown above the message. |
| `Priority` | no | `1` to `5`, or `min`, `low`, `default`, `high`, `urgent` (`max` also means 5). |
| `Tags` | no | Comma-separated; emoji short codes such as `warning` render as icons. |
| `ClickUrl` | no | An absolute `http` or `https` URL opened when the notification is tapped. |
| `Topic` | no | Overrides the instance's topic for this message. |

Each input can be set in the block's configuration panel or wired from another block.

Outputs: `Success`, `Error` (empty on success) and `MessageId`, the id ntfy assigned to the message (empty on
failure or when the answer carries none). An invalid input, a missing permission, an `InstanceId` that is not an
ntfy instance, a misconfigured instance, an HTTP or egress failure, a timeout or a refusal completes the block with
`Success` false and the reason in `Error`. An invalid input fails before anything is sent. The block is not
idempotent: every run publishes another message.

## Health

| State | When |
|---|---|
| NotConfigured | The configuration is invalid; the message says why. |
| Healthy | `Publishing to <server host>.` |
| Degraded | `http.outbound` is not granted, or the last notification or forwarded alert this replica sent through the sink was not delivered. It clears on the next successful delivery. |

Health is per replica and kept in memory; the `Ntfy.Publish` block does not change it.

A sink delivery the server did not take (unreachable, refused, timed out, or a misconfigured instance) throws with
the reason. Reeve then retries it for up to 24 hours, for an alert and for a workflow notification alike; the
workflow's notification block does not fail. A forwarded system alert that fails is logged as a warning.

## Limits

- One topic receives the notifications of every user: Reeve fans each automation notification out to all sinks,
  whoever owns the automation.
- Long text is cut, not refused. With ntfy's default limits a server without attachment storage refuses a message of
  4096 bytes or more, a request body of 8192 bytes or more, and a title over 1024 bytes. The plugin shortens the
  message on a character boundary until the encoded request fits, shortens the title likewise, and marks each cut
  with `…`. If the block's tags or click URL alone make the request too large, ntfy's refusal is reported instead.
- Each request times out after 10 seconds and is not retried by the plugin.
- Up to 256 forwarded alerts wait to be published per replica; beyond that new ones are dropped with a warning.
  Alerts still waiting when a replica stops are lost.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| The setup form says HTTP 403 | The credential may not publish to the topic. Give it write access. |
| The setup form passes, but deliveries fail with an egress error | The operator withheld the plugin's hosts. Grant them on the plugin's permissions page. |
| HTTP 3xx | The server redirected the publish, which is not followed. Use the address it redirects to, often `https://`. |
| Forwarded alerts never arrive | Check that `http.outbound` is granted, *Forward system alerts* is on and the alert is not Info, and look for a warning from `NtfyAlertSubscriber` in the backend log (a full queue or a failed publish). |
| A plugin issue at or above the delivery threshold arrives twice | The instance is selected for alert delivery and also forwards system alerts. Untick *Forward system alerts*. |

## How it works

See the [reference page](../../docs/reference/ntfy.md).
