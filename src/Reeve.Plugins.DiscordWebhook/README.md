# Discord Webhook

Posts messages from Reeve to a Discord channel through a webhook. An instance is used two ways:

- by the `Discord.SendMessage` workflow block, which posts a message or an embed;
- by forwarding Reeve's warning, error and critical system alerts as embeds, to every running instance.

The plugin is not a notification sink, so the *Send Notification* block does not reach it.

## Requirements

- A Reeve host with Reeve SDK 1.13.0 support.
- A Discord webhook URL: in your Discord server settings, open Integrations, then Webhooks, then New Webhook, choose a
  channel and copy the URL.

## Installation

Install **Discord Webhook** from the plugin marketplace in Reeve, where the official index lists it, then add an
instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/discord-webhook`.

Installing, updating or re-granting the plugin swaps the workflow block and alert forwarding in place. If Reeve
reports *Requires restart*, they could not be swapped; restart the backend.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `WebhookUrl` | Text, sensitive | yes | | `https://discord.com/api/webhooks/<id>/<token>`; `ptb.discord.com` and `canary.discord.com` are accepted too. |
| `DisplayName` | Text | no | `Reeve` | The username the messages appear under. |
| `AvatarUrl` | Text | no | | An absolute URL of the avatar image. |

Sensitive fields are stored encrypted.

The setup flow is an information card followed by a form. Submitting the form checks the URL with a `GET`, which
returns the webhook's metadata without posting anything to the channel. A malformed URL, a refusal, a timeout (5
seconds) or an unreachable Discord keeps you on the form with the reason.

Editing means entering every field again: the form does not show the stored values, starts the display name at
`Reeve` and the avatar blank, and saves all three fields. Leaving the avatar blank on an edit clears it.

## Permissions

| Permission | Why |
|---|---|
| `http.outbound` to `discord.com`, `ptb.discord.com`, `canary.discord.com` | Checks the webhook and posts to it. |
| `settings` | The workflow block and alert forwarding read the instance's stored configuration. |

Without either permission the block fails with a message naming it, and alerts are not posted (a warning is
logged).

## The `Discord.SendMessage` block

| Input | Required | Meaning |
|---|---|---|
| `InstanceId` | yes | The Discord Webhook instance to post through. |
| `Content` | yes | The message text, or the embed description when `EmbedTitle` is set. |
| `EmbedTitle` | no | Posts the message as an embed with this title. |
| `EmbedColor` | no | The embed's colour as a whole number from 0 to 16777215 (`0xFFFFFF`). |
| `AllowMentions` | no | `true` lets `@everyone`, `@here`, user and role mentions in `Content` ping as Discord would. Default `false`: mentions show as text and ping no one. |

Outputs: `Success` and `Error` (empty on success). An invalid input, a missing permission, an instance with no
webhook URL, an HTTP or egress failure, a timeout (5 seconds) or a refusal from Discord completes the block with
`Success` false and the reason in `Error`; for a refusal that is Discord's response body. The block posts once and
does not wait out a rate limit, and it does not shorten text: Discord refuses a post whose fields exceed its
limits.

## System alerts

Every warning, error and critical alert is posted as an embed to each running instance: yellow for a warning, red
otherwise, with the alert code as title and the fix hint under the message. Info alerts are not posted. The title is
cut to 256 characters and the description to 4096, Discord's limits, on a character boundary and marked with `…`,
because an over-long field makes Discord refuse the whole post.

Each post times out after 5 seconds. A rate-limited post (`429`) is retried after the wait Discord asks for, up to
four attempts. A wait over 30 seconds, an egress refusal, a timeout or any other refusal fails the post for that
instance only, with a warning in the log. One queue serves every instance, so a long rate limit on one webhook
delays the others. Up to 256 alerts wait per replica; beyond that new ones are dropped with a warning, and alerts
still waiting when a replica stops are lost.

## Health

| State | When |
|---|---|
| Healthy | A webhook URL is configured. |
| Degraded | `Webhook URL is not configured.` |

Health does not reflect deliveries; failed posts are in the backend log.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| The setup form says Discord rejected the webhook (HTTP 401 or 404) | The webhook was deleted or the token in the URL is wrong. Copy the URL again from Discord. |
| Alerts are not posted | Check that the instance is running and that `settings` and `http.outbound` are granted; the backend log names the alert and the reason. |
| Alerts arrive late after a burst | Discord is rate-limiting the webhook; posts wait up to 30 seconds per attempt. |
| Health is Degraded, or a post fails, with "WebhookUrl is not an https://discord.com/api/webhooks/<id>/<token> URL" | The stored URL was set outside the setup flow and is not a Discord webhook URL, for example `http://` or a query other than `thread_id` and `wait`. Run the setup flow again. |
| `@everyone` or a role mention in a message does not ping anyone | Intended: alerts never ping, and the `Discord.SendMessage` block pings only with `AllowMentions` set to true. Text written by devices must not notify the whole server. |

## How it works

See the [reference page](../../docs/reference/discord-webhook.md).
