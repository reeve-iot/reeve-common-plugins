# Notifications

A notification sink with four independent channels: an HTTP webhook, email over SMTP, and push through
Firebase Cloud Messaging (FCM) and the Apple Push Notification service (APNs). Configure only the channels you
want. Workflow notification blocks send to every running sink, and Reeve's alert delivery sends to the sinks you
select.

## Requirements

- A Reeve host with Reeve SDK 1.4.0 support.
- For email, an SMTP server the Reeve backend can reach.
- For push, a client app that registers its own push token with Reeve for the user being notified
  (`POST /api/users/me/push-devices` with `platform` `Android`, `iOS` or `Web` and the `token`), built against
  the same Firebase project or Apple bundle as the credentials entered here. The Reeve mobile app registers no
  push token, so push sends nothing to it.

## Installation

Install **Notifications (Webhook, Email, FCM)** from the plugin marketplace in Reeve, where the official index
lists it, then add an instance under Integrations. The release artifact is
`ghcr.io/reeve-iot/reeve-common-plugins/notifications`.

To receive system alerts, select the instance in the alert delivery settings on the Alerts tab (see Reeve's
[alerts reference](https://github.com/reeve-iot/reeve/blob/v1.0.0/docs/reference/alerts.md)).

## Configuration

A channel is on when its key field is set: `WebhookUrl`, `SmtpHost`, `FcmServiceAccountJson` or `ApnsTeamId`.

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `WebhookUrl` | Text, sensitive | no | | `http` or `https` URL to call, without embedded credentials; may be a secret reference |
| `WebhookMethod` | Text | no | `POST` | `POST`, `PUT`, `PATCH`, `GET` or `DELETE`, in any case |
| `SmtpHost` | Text | no | | SMTP server host name |
| `SmtpPort` | Integer | no | `587` | SMTP server port; a value that is not a number is read as 587 |
| `SmtpSecurity` | Select | yes | `Auto` | `Auto`, `StartTls`, `SslOnConnect` or `None`, exactly as written; see below |
| `SmtpUsername` | Text | no | | SMTP user; the client logs in only when both user and password are set |
| `SmtpPassword` | Password, sensitive | no | | SMTP password |
| `SmtpFrom` | Text | no | `reeve@example.com` | Sender address |
| `SmtpTo` | Text | no | | Recipient address; required for the email channel |
| `FcmServiceAccountJson` | Large text, sensitive | no | | The Firebase service-account JSON key |
| `ApnsP8Key` | Large text, sensitive | no | | The APNs `.p8` private key (PEM) |
| `ApnsKeyId` | Text | no | | The 10-character key id of the `.p8` key |
| `ApnsTeamId` | Text | no | | The Apple Developer team id |
| `ApnsBundleId` | Text | no | | The app's bundle id, sent as the APNs topic |

`SmtpSecurity` values:

| Value | Behaviour |
|---|---|
| `Auto` | Implicit TLS on port 465; on any other port, STARTTLS when the server offers it, plaintext when it does not. Over plaintext the client does not log in: with `SmtpUsername` and `SmtpPassword` set, the send fails rather than reveal the password |
| `StartTls` | STARTTLS required; use it for a port-587 submission server that must not fall back to plaintext |
| `SslOnConnect` | Implicit TLS on any port |
| `None` | No encryption; the password, when set, is sent in plaintext |

Any other `SmtpSecurity` value makes the instance NotConfigured with the value named, and the email channel
fails every send. Sensitive fields are stored encrypted and never written to the log; the webhook URL is
sensitive because tokens often sit in its query string.

## Permissions

| Permission | Why |
|---|---|
| `http.outbound` with hosts `config:WebhookUrl:url`, `fcm.googleapis.com`, `api.push.apple.com` | The webhook's host on the URL's port (or 80/443 by scheme), and the two push services. |
| `users.push` | Read the push devices a user registered, and remove the ones a push service reports as unregistered. |

A webhook to a service on your own network, such as `http://192.168.1.20:8123/api/webhook/…`, needs no extra
opt-in. Two connections bypass the host list and need direct network access from the backend: SMTP, and the FCM
OAuth token exchange to the `token_uri` of the service-account JSON (normally `oauth2.googleapis.com`).

## What is sent

- Webhook: a JSON body `{"title", "message", "level", "timestamp"}`, with `level` `info` when the sender gives
  none; `GET` and `DELETE` send no body. Any non-2xx answer is a failure.
- Email: a plain-text message with the title as subject.
- FCM: one message per registered device of the user. When APNs is also configured, FCM serves only the
  non-iOS devices.
- APNs: an alert push with badge 1 and the default sound to each iOS device of the user, on the production
  APNs endpoint.

A push channel applies only to a notification for a user who has a device it can reach. An alert names no user,
so alerts never send push. A device that FCM or APNs reports as unregistered is removed from Reeve.

## Delivery guarantees

A send succeeds only when every channel that applies took the notification. It fails when any applicable channel
fails or when none applies: nothing configured, a push-only instance used for an alert or for a user with no
reachable device, or a send whose only channels were push and every device was reported unregistered. An
unregistered device does not fail a send that another device or channel took.

The plugin sets no timeout of its own: an HTTP request waits up to 100 seconds and SMTP uses the mail client's
default. Reeve limits each alert delivery call to 30 seconds.

Alert delivery runs on one replica. A failed or timed-out call, or an instance that is not running on that
replica, is retried after 30 seconds, 2 minutes, 10 minutes and 30 minutes; the fifth failed attempt marks the
delivery Failed. Delivery is at least once, and the whole instance is retried, so a channel that took the first
attempt can receive the notification twice. Put channels that must not repeat in an instance of their own.

## Testing a configuration

The test notification runs the configured channels one after another and reports each separately, so one failure
does not hide the others. A webhook rejected before sending (a non-`http(s)` URL, a URL with embedded credentials,
or a method outside the list) is reported as failed with the reason; a real send with such a webhook fails the
same way. A push channel is reported as failed when the testing user has no device it serves, every device was
unregistered, an APNs field is missing, the credentials cannot sign a request, or the push service refuses the
notification.

## Health

| State | When |
|---|---|
| Healthy | `Notifications plugin is ready.` |
| NotConfigured | `SMTP security '…' is not one of …` |

Health does not reflect deliveries.

## Troubleshooting

| Symptom | Fix |
|---|---|
| The webhook fails with a 3xx status or an egress refusal after a redirect | A redirect is followed only for `GET`, and only to the same host and port. With any other method a 3xx answer fails the delivery. Enter the final URL, for example the `https` one. |
| NotConfigured: `SMTP security '…' is not one of …` | Pick one of the four `SmtpSecurity` values. |
| Email fails with "SMTP 'To' address is not configured" | Set `SmtpTo`. |
| Email fails with "The SMTP server did not offer TLS, so the password was not sent" | The server answered without STARTTLS under `Auto`. Use `SslOnConnect` (port 465) or `StartTls` if the server supports TLS; choose `None` only if sending the password in plaintext is acceptable on your network. |
| Push never arrives | The user has no push device registered by an app built for these credentials. |
| `APNs <field> is not configured` | Fill in all four APNs fields. |
| A send fails with "No notification channel is configured" | Set at least one key field. |
| An alert sink fails with "No notification channel applies" | The instance has only push channels; alerts carry no user. Add a webhook or email channel. |
| Alerts never reach the instance | Select it in the alert delivery settings and check that the alert reaches the delivery threshold. |

## How it works

Egress and push routing are described on the [reference page](../../docs/reference/notifications.md).
