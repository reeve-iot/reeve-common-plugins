using System.Net;
using System.Net.Http;

namespace Reeve.Plugins.DLNA;

/// <summary>
/// Keeps every request the plugin makes for a renderer on that renderer's host. A description may name its control
/// and service-description URLs by another name for the same machine (a hostname where the description was fetched
/// by IP, or the reverse), so two hosts count as the same when their names match or they resolve to a common address.
/// The SDK's HTTP client cannot be told not to follow redirects, so responses are checked for the host they finally
/// came from.
/// </summary>
internal sealed class DlnaHostGuard(Func<string, CancellationToken, Task<IPAddress[]>> resolve, TimeSpan resolveTimeout)
{
    public static readonly DlnaHostGuard Default = new(Dns.GetHostAddressesAsync, TimeSpan.FromSeconds(5));

    public async Task<bool> SameHostAsync(Uri origin, Uri candidate, CancellationToken ct)
    {
        if (candidate.Scheme is not ("http" or "https")) return false;
        if (string.Equals(origin.IdnHost, candidate.IdnHost, StringComparison.OrdinalIgnoreCase)) return true;

        var originAddresses = await AddressesAsync(origin.IdnHost, ct);
        if (originAddresses.Count == 0) return false;
        var candidateAddresses = await AddressesAsync(candidate.IdnHost, ct);
        return originAddresses.Overlaps(candidateAddresses);
    }

    /// <summary>
    /// Returns the description with every URL off the description's host dropped, or <c>null</c> when the AVTransport
    /// control URL, without which there is no renderer, is one of them.
    /// </summary>
    public async Task<RendererDescription?> ConfineAsync(RendererDescription description, string descriptionUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(descriptionUrl, UriKind.Absolute, out var origin)) return null;

        var av = await KeepAsync(origin, description.AvTransportControlUrl, ct);
        if (av.Length == 0) return null;
        var rc = await KeepAsync(origin, description.RenderingControlControlUrl, ct);
        var scpd = rc.Length == 0 ? "" : await KeepAsync(origin, description.RenderingControlScpdUrl, ct);
        return description with { AvTransportControlUrl = av, RenderingControlControlUrl = rc, RenderingControlScpdUrl = scpd };
    }

    /// <summary>Throws when a response was finally served by another host than the one asked, after redirects.</summary>
    public async Task EnsureNotRedirectedAwayAsync(HttpResponseMessage response, Uri requested, CancellationToken ct)
    {
        if (response.RequestMessage?.RequestUri is not { IsAbsoluteUri: true } final) return;
        if (await SameHostAsync(requested, final, ct)) return;
        throw new HttpRequestException($"The renderer at {requested.IdnHost} redirected to another host; the response was ignored.");
    }

    private async Task<string> KeepAsync(Uri origin, string url, CancellationToken ct) =>
        url.Length > 0 && Uri.TryCreate(url, UriKind.Absolute, out var candidate) && await SameHostAsync(origin, candidate, ct)
            ? url
            : "";

    private async Task<HashSet<IPAddress>> AddressesAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal)) return [Normalize(literal)];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(resolveTimeout);
        try
        {
            return (await resolve(host, timeout.Token)).Select(Normalize).ToHashSet();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return [];
        }
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
