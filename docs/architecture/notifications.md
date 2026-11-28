# Notification plugins

Three plugins send notifications:

- Notifications (webhook, email, FCM and APNs push) and ntfy are notification sinks. Workflows send to them, and
  Reeve's alert delivery sends to the instances selected in its delivery settings.
- Discord Webhook and ntfy also subscribe to the host's system-alert bus and forward alerts themselves, and each
  exports a workflow block.

What each one sends, its limits and its troubleshooting are in its README:
[Notifications](../../src/Reeve.Plugins.Notifications/README.md),
[Discord Webhook](../../src/Reeve.Plugins.DiscordWebhook/README.md), [ntfy](../../src/Reeve.Plugins.Ntfy/README.md).

## Alert subscribers queue and return

The host delivers an alert to its subscribers one after another, awaiting each, on the path that raised the alert.
A subscriber that posted inline would stall the plugin that raised the alert and every subscriber after it. The
Discord and ntfy subscribers therefore put the alert on a queue and return at once, and a background loop posts it.

Every alert that arrives is forwarded on the replica it arrives on. There is no lease and no de-duplication.

A subscriber runs outside any instance, with only the grant-scoped host facade and a logger (see
[load contexts](plugin-conventions.md#load-contexts)). It finds its instances by type name and reads their
configuration through the `settings` permission.

Installing, upgrading or re-granting a plugin swaps its subscriber in place on each replica, with no restart. A
subscriber that could not be built or activated waits for a restart, and the install then reads Requires restart.

## Setup checks

The guided setup of ntfy and Discord checks the target before it saves the instance, and a failed check keeps the
operator on the form with the reason. ntfy publishes one real message to the topic, because ntfy cannot confirm write
access any other way. Discord reads the webhook with a `GET` and posts nothing.

A check runs with the permissions and hosts the plugin requests, so it proves the server, the topic or webhook and
the credentials, but not the operator's grant. Real deliveries are the evidence: a failed ntfy delivery marks the
instance Degraded, and a failed Discord post is logged.
