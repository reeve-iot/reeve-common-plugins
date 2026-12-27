using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.DLNA;

internal sealed record ResolvedRenderer(RendererDescription Desc, int VolumeMax);

internal sealed partial class DlnaDiscoveryService(
    IPluginHostServices host, System.Net.Http.HttpClient http,
    Func<CancellationToken, Task<IReadOnlyList<string>>> searchLocations,
    DlnaHostGuard? hostGuard = null)
{
    private readonly DlnaHostGuard guard = hostGuard ?? DlnaHostGuard.Default;

    private const string MediaRenderer = "urn:schemas-upnp-org:device:MediaRenderer:1";
    public event Func<RendererDescription, int, Task>? OnRendererDiscovered;

    internal const int MaxLocationsPerScan = 64;
    internal const int MaxLocationsPerResponder = 4;

    public static async Task<IReadOnlyList<string>> SearchLanAsync(CancellationToken ct)
    {
        var devices = await LanDiscoveryHelper.SearchSsdpAsync(MediaRenderer, TimeSpan.FromSeconds(3), ct);
        return SelectLocations(devices.Select(d => (d.Location, (string?)d.Address)));
    }

    // One responder may announce only a few descriptions, so a single host cannot crowd real renderers out of the
    // per-scan limit.
    internal static IReadOnlyList<string> SelectLocations(IEnumerable<(string? Location, string? Responder)> answers) =>
        answers
            .Where(a => a.Location is not null && LocationMatchesResponder(a.Location, a.Responder))
            .DistinctBy(a => a.Location, StringComparer.Ordinal)
            .GroupBy(a => a.Responder ?? "", StringComparer.OrdinalIgnoreCase)
            .SelectMany(g => g.Take(MaxLocationsPerResponder))
            .Select(a => a.Location!)
            .ToList();

    // A responder may only announce a description on its own address; otherwise any LAN host could make the plugin
    // fetch, and later POST to, URLs on other hosts.
    internal static bool LocationMatchesResponder(string location, string? responder)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return false;
        if (string.IsNullOrEmpty(responder)) return true;
        if (!System.Net.IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var host)
            || !System.Net.IPAddress.TryParse(responder, out var from))
            return false;
        return Normalize(host).Equals(Normalize(from));

        static System.Net.IPAddress Normalize(System.Net.IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
    }

    public async Task DiscoverAsync(CancellationToken ct)
    {
        var locations = await searchLocations(ct);
        if (locations.Count > MaxLocationsPerScan)
            host.Logger.LogWarning("[dlna] {Count} renderers answered the search; only the first {Max} are resolved.", locations.Count, MaxLocationsPerScan);
        foreach (var location in locations.Take(MaxLocationsPerScan))
        {
            var resolved = await ResolveAsync(location, ct);
            if (resolved is not null && OnRendererDiscovered is not null)
                await OnRendererDiscovered(resolved.Desc, resolved.VolumeMax);
        }
    }

    public async Task<ResolvedRenderer?> ResolveAsync(
        string descriptionUrl, CancellationToken ct, LogLevel failureLevel = LogLevel.Warning)
    {
        try
        {
            var xml = await GetConfinedStringAsync(descriptionUrl, ct);
            if (!UpnpDeviceDescription.TryParse(xml, descriptionUrl, out var parsed) || parsed is null) return null;
            if (await guard.ConfineAsync(parsed, descriptionUrl, ct) is not { } desc)
            {
                LogControlElsewhere(host.Logger, failureLevel, descriptionUrl);
                return null;
            }
            return new ResolvedRenderer(desc, await ReadVolumeMaxAsync(desc, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogResolveFailed(host.Logger, failureLevel, ex, descriptionUrl);
            return null;
        }
    }

    private async Task<int> ReadVolumeMaxAsync(RendererDescription desc, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(desc.RenderingControlScpdUrl)) return 100;
        try
        {
            var scpd = await GetConfinedStringAsync(desc.RenderingControlScpdUrl, ct);
            return UpnpScpd.ParseVolumeMax(scpd) ?? 100;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogScpdReadFailed(host.Logger, ex, desc.RenderingControlScpdUrl);
            return 100;
        }
    }

    private async Task<string> GetConfinedStringAsync(string url, CancellationToken ct)
    {
        var uri = new Uri(url);
        using var response = await http.GetAsync(uri, ct);
        await guard.EnsureNotRedirectedAwayAsync(response, uri, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    [LoggerMessage(Message = "[dlna] ignored the renderer described at {Url}: its AVTransport control URL is on another host.")]
    private static partial void LogControlElsewhere(ILogger logger, LogLevel level, string url);

    [LoggerMessage(Message = "[dlna] failed to resolve {Url}")]
    private static partial void LogResolveFailed(ILogger logger, LogLevel level, Exception exception, string url);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[dlna] failed to read RenderingControl SCPD at {Url}; defaulting volumeMax=100")]
    private static partial void LogScpdReadFailed(ILogger logger, Exception exception, string url);
}
