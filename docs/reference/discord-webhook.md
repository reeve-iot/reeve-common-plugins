# Discord Webhook internals

Configuration, limits and usage are in the [plugin README](../../src/Reeve.Plugins.DiscordWebhook/README.md).

## Posting

A post is a `POST` of JSON to the webhook URL with `username`, `avatar_url`, either `content` or one embed
(`title`, `description`, optional `color`), and `allowed_mentions` set to `{"parse": []}`. Discord then pings no
one, so an `@everyone`, `@here`, user or role mention in a device name or alert text shows as plain text. Only the
`Discord.SendMessage` block with `AllowMentions` set to true leaves `allowed_mentions` out; alerts always suppress
mentions.

A webhook URL is accepted when, after trimming surrounding whitespace, it is `https` on the default port with no
user info or fragment, its host is `discord.com`, `ptb.discord.com` or `canary.discord.com`, its path is
`/api/webhooks/<digits>/<token>` with an optional API version (`/api/v10/webhooks/...`) and an optional trailing
slash, and its query holds only `thread_id=<digits>` and `wait=true|false`. The setup flow applies this check
before storing the URL. The plain configuration schema does not, so every post and the health report check the
stored URL again: a post with a URL that fails sends nothing, and health is Degraded. The token in the URL is never
sent over plain `http` or to another host. The plugin's host list limits egress to the same three hosts.

## Alert forwarding

See [alert subscribers](../architecture/notifications.md#alert-subscribers-queue-and-return). For each alert the
alert subscriber reads every running instance's webhook from the stored configuration through `settings` and posts
through `http.outbound`.

A `429` is waited out for the longer of the `X-RateLimit-Reset-After` and `Retry-After` headers; the body's
`retry_after` is ignored.
