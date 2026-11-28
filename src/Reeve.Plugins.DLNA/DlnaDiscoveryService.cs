using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.DLNA;

internal sealed record ResolvedRenderer(RendererDescription Desc, int VolumeMax);

internal sealed class DlnaDiscoveryService(
    IPluginHostServices host, System.Net.Http.HttpClient http,
    Func<CancellationToken, Task<IReadOnlyList<string>>> searchLocations)
{
    private const string MediaRenderer = "urn:schemas-upnp-org:device:MediaRenderer:1";
    public event Func<RendererDescription, int, Task>? OnRendererDiscovered;

    public static async Task<IReadOnlyList<string>> SearchLanAsync(CancellationToken ct)
    {
        var devices = await LanDiscoveryHelper.SearchSsdpAsync(MediaRenderer, TimeSpan.FromSeconds(3), ct);
        return devices.Select(d => d.Location).OfType<string>().ToList();
    }

    public async Task DiscoverAsync(CancellationToken ct)
    {
        foreach (var location in await searchLocations(ct))
        {
            var resolved = await ResolveAsync(location, ct);
            if (resolved is not null && OnRendererDiscovered is not null)
                await OnRendererDiscovered(resolved.Desc, resolved.VolumeMax);
        }
    }

    public async Task<ResolvedRenderer?> ResolveAsync(string descriptionUrl, CancellationToken ct)
    {
        try
        {
            var xml = await http.GetStringAsync(descriptionUrl, ct);
            if (!UpnpDeviceDescription.TryParse(xml, descriptionUrl, out var desc) || desc is null) return null;
            return new ResolvedRenderer(desc, await ReadVolumeMaxAsync(desc, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            host.Logger.LogWarning(ex, "[dlna] failed to resolve {Url}", descriptionUrl);
            return null;
        }
    }

    private async Task<int> ReadVolumeMaxAsync(RendererDescription desc, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(desc.RenderingControlScpdUrl)) return 100;
        try
        {
            var scpd = await http.GetStringAsync(desc.RenderingControlScpdUrl, ct);
            return UpnpScpd.ParseVolumeMax(scpd) ?? 100;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            host.Logger.LogDebug(ex, "[dlna] failed to read RenderingControl SCPD at {Url}; defaulting volumeMax=100", desc.RenderingControlScpdUrl);
            return 100;
        }
    }
}
