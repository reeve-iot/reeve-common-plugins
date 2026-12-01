# Discord Webhook internals

Configuration, limits and usage are in the [plugin README](../../src/Reeve.Plugins.DiscordWebhook/README.md).

## Posting

A post is a `POST` of JSON to the webhook URL with `username`, `avatar_url`, either `content` or one embed
(`title`, `description`, optional `color`), and `allowed_mentions` set to `{"parse": []}`. Discord then pings no
one, so an `@everyone`, `@here`, user or role mention in a device name or alert text shows as plain text.

The setup flow accepts only URLs matching
`https://(discord.com|ptb.discord.com|canary.discord.com)/api/webhooks/<digits>/<token>`. The plain configuration
schema does not check the pattern, so every post checks the stored URL against it again and posts nothing when it
does not match: the token in the URL is never sent over plain `http`. The plugin's host list limits egress to the
same three hosts.

## Alert forwarding

See [alert subscribers](../architecture/notifications.md#alert-subscribers-queue-and-return). For each alert the
alert subscriber reads every running instance's webhook from the stored configuration through `settings` and posts
through `http.outbound`.

A `429` is waited out for the longer of the `X-RateLimit-Reset-After` and `Retry-After` headers; the body's
`retry_after` is ignored.
