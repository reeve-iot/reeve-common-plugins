# ntfy internals

Configuration, limits and usage are in the [plugin README](../../src/Reeve.Plugins.Ntfy/README.md).

## Publishing

Every publish is a `POST` of a JSON body to the server root (`{"topic", "message", "title", "priority", "tags",
"click"}`), not ntfy's header form, so non-ASCII titles need no header encoding. The JSON is written with relaxed
escaping and sent as UTF-8.

A failure becomes a message naming the HTTP status and ntfy's `error` field, with a hint for 3xx, 401, 403 and 429.
An egress refusal is reported with the host's reason.

## Setup flow

The flow is one form step. On create, a blank server becomes `https://ntfy.sh` and the probe always runs. On edit,
the host passes the stored configuration with secrets redacted, so the plugin cannot read a saved credential back.
The flow returns only the fields that were entered, plus the cleared credential fields, and the host merges them
over the stored configuration. `ForwardSystemAlerts` is always returned, because a Boolean field cannot be left
blank.

## Alert forwarding

See [alert subscribers](../architecture/notifications.md#alert-subscribers-queue-and-return). For each alert the
alert subscriber calls the sink of every running ntfy instance whose stored `ForwardSystemAlerts` is on. An instance
whose configuration cannot be read gets the alert anyway, and a warning is logged.

## Workflow block

The block reads its instance's configuration through the `settings` facade and publishes through `http.outbound`.
An `InstanceId` that the `settings` grant does not cover is reported as not an ntfy instance.
