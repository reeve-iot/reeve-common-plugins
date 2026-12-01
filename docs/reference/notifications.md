# Notifications internals

Configuration, delivery guarantees and troubleshooting are in the
[plugin README](../../src/Reeve.Plugins.Notifications/README.md).

## Sending

The plugin is a notification sink that holds no connection, lease or background work. A send builds one delivery per
applicable channel, runs them in parallel and waits for all of them.

## Egress

The webhook, FCM and APNs requests use the host's guarded HTTP client, which checks each request against the granted
hosts and the address rules of the backend's egress guard.

SMTP goes through MailKit on its own socket. Under `SmtpSecurity` `Auto` the client authenticates only once the
connection is encrypted, so a server, or an attacker on the path, that strips STARTTLS gets a failed send instead of
the password. The webhook request times out after 30 seconds. The FCM access token is fetched by the Google auth library from the
service account's `token_uri`.

## Push routing

The plugin reads the user's registered devices through the `users.push` facade. APNs takes the devices whose
platform is `ios`. A failed device lookup fails every configured push channel.

| Service | Request | Credentials | Device removed on |
|---|---|---|---|
| FCM | HTTP v1 API, `https://fcm.googleapis.com/v1/projects/<project id>/messages:send`, one request per device with a `notification` title and body | cached per service-account JSON | `404` whose body contains `UNREGISTERED` |
| APNs | `https://api.push.apple.com/3/device/<token>` with `apns-topic` set to the bundle id and `apns-push-type: alert` | ES256 JWT signed with the `.p8` key, cached per team and key id | `410` |

Devices of one channel are sent to in parallel. The channel fails when any device fails for another reason than
being unregistered.
