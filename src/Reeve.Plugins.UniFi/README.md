# UniFi

A discovery provider. On each discovery scan it asks a UniFi controller's local Network API for the clients
it knows and offers each one, keyed by MAC address, as a discovery candidate in Reeve. This finds devices
where mDNS and SSDP cannot reach: across VLANs, and devices that never announce themselves.

The plugin controls nothing and creates no devices. Adopting a candidate is left to the plugin that speaks
to that device.

## Requirements

- A UniFi controller that serves the Network integration API under `/proxy/network/integration/v1`, and an
  API key for it. Create the key under
  Settings > Control Plane > Integrations.
- The Reeve backend can reach the controller over HTTP(S).
- A Reeve host with Reeve SDK 1.14.1 support.

## Installation

Install **UniFi** from the plugin marketplace in Reeve, where the official index lists it, then add an
instance under Integrations. The release artifact is `ghcr.io/reeve-iot/reeve-common-plugins/unifi`.

## Configuration

| Key | Type | Required | Default | Meaning |
|---|---|---|---|---|
| `ControllerUrl` | Text | yes | | Base URL of the controller, e.g. `https://192.168.1.1`. Must be an absolute `http` or `https` URL. |
| `ApiKey` | Password | yes | | Controller API key, sent as `X-API-KEY`. Stored encrypted and never logged. |
| `Site` | Text | no | `default` | Name of the controller site to read, compared case-insensitively. When no site has that name, the first site the controller lists is used. |
| `PinnedCertSha256` | Text | no | | SHA-256 of the controller's leaf certificate (DER) in hex, any letter case; `:`, `-` and spaces are ignored. When set, the controller is trusted by this pin alone and chain validation is skipped for its host. Needed for a controller using its default self-signed certificate. |

There is no option to skip TLS verification: a self-signed controller is trusted by pinning its certificate
thumbprint instead.

## Permissions

| Permission | Why |
|---|---|
| `http.outbound` (required) | to call the controller API |

The only host is `config:ControllerUrl:url`: an instance reaches the controller its own `ControllerUrl` names,
on that URL's port or the scheme's default, and nothing else. A redirect to another port is refused, so a
controller that redirects `http` to `https` is unreachable through an `http://` URL. See
[permissions and egress](../../docs/operations/configuration.md#permissions-and-egress) for how the host list works.

## Devices and capabilities

None directly. Each client with a MAC address becomes a discovery candidate of provider type `unifi`,
identified by its MAC address, with this metadata:

| Key | Value |
|---|---|
| `mac` | the client's MAC address |
| `oui` | the first six hex digits of the MAC, upper case |
| `ip` | the client's IP address, when the controller reports one |
| `hostname` | the client's name on the controller, when present |
| `connectionType` | the client's connection type as the controller reports it, when present |

Candidates carry no suggested plugin type.

## Health

| State | When |
|---|---|
| NotConfigured | `ControllerUrl` or `ApiKey` is empty |
| Healthy | before the first scan, or the last scan succeeded (`Discovered N client(s) from the UniFi controller at <host>.`) |
| Degraded | the last scan failed; the message gives the reason |

## Limits

- One instance reads one site of one controller.
- A scan reads at most 100 pages of 100 clients, so at most 10,000 clients.
- Requests time out after 10 s.

## Troubleshooting

| Degraded message | Cause and fix |
|---|---|
| `Controller URL '…' is not a valid absolute http(s) URL.` | Enter the full URL with its scheme, e.g. `https://192.168.1.1`. |
| `The 'http.outbound' permission is not granted, …` | Grant the permission to the plugin. |
| `Cannot reach the UniFi controller at <host>: …` | Listing the sites failed. The message carries the underlying error: the controller is unreachable, its certificate does not match `PinnedCertSha256`, the egress guard refused the request, the URL is `http://` on a controller that redirects to `https`, or the controller answered with an error status such as 401 for a wrong API key. |
| `The UniFi controller at <host> returned HTTP … for the client list (check the API key).` | The sites were listed but the client list was refused. Check the API key's access. |
| `Cannot list clients from the UniFi controller at <host>: …` | The client list request failed; the message carries the error. |
| `The UniFi controller at <host> returned no sites.` | The API key sees no site on this controller. |

## How it works

See the [reference page](../../docs/reference/unifi.md).
