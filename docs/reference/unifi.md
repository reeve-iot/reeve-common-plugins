# UniFi internals

Configuration, candidate metadata and troubleshooting are in the [plugin README](../../src/Reeve.Plugins.UniFi/README.md).

## Connection model

The plugin keeps no connection. Each discovery scan the host runs is one pass with a fresh HTTP client from the
host's egress service.

An instance whose URL or API key is empty returns no candidates before touching egress. Without the
`http.outbound` grant the scan returns no candidates and the instance reports Degraded.

## Protocol

All requests go to `<ControllerUrl>/proxy/network/integration/v1`:

1. `GET /sites` lists the sites.
2. `GET /sites/{id}/clients?offset=<n>&limit=100` pages through the clients. Paging stops at an empty page,
   when the offset reaches `totalCount`, at a missing `data` array, or after 100 pages.

## Failure handling

The result of the last scan is kept in memory and drives health. A failure listing the sites, or no sites at
all, ends the scan with no candidates and Degraded. A failure on a client page stops paging; the scan is Degraded
only when it found no candidates, so a partial list counts as a successful scan. A scan cancelled while paging
also counts as successful with what it found so far, and a first client page without a `data` array is a
successful scan of 0 clients.
