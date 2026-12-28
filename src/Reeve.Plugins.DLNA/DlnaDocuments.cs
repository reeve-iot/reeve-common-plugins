using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.DLNA;

internal sealed partial class DlnaDocuments(System.Net.Http.HttpClient http, DlnaHostGuard guard)
{
    internal const int WholePercentScale = 100;

    public async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        var uri = new Uri(url);
        using var response = await http.GetAsync(uri, ct);
        return await ReadAsync(response, uri, ct);
    }

    public async Task<string?> ReadUdnAsync(string url, ILogger logger, CancellationToken ct)
    {
        try
        {
            return UpnpDeviceDescription.ReadUdn(await GetStringAsync(url, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogDescriptionReadFailed(logger, ex, url);
            return null;
        }
    }

    public async Task<int?> ReadVolumeMaxAsync(RendererDescription desc, ILogger logger, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(desc.RenderingControlScpdUrl)) return WholePercentScale;

        var uri = new Uri(desc.RenderingControlScpdUrl);
        var answered = false;
        try
        {
            using var response = await http.GetAsync(uri, ct);
            answered = (int)response.StatusCode < 500;
            return UpnpScpd.ParseVolumeMax(await ReadAsync(response, uri, ct)) ?? WholePercentScale;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogScpdReadFailed(logger, ex, desc.RenderingControlScpdUrl);
            return answered ? WholePercentScale : null;
        }
    }

    private async Task<string> ReadAsync(System.Net.Http.HttpResponseMessage response, Uri requested, CancellationToken ct)
    {
        await guard.EnsureNotRedirectedAwayAsync(response, requested, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[dlna] failed to read the description at {Url}")]
    private static partial void LogDescriptionReadFailed(ILogger logger, Exception exception, string url);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[dlna] failed to read RenderingControl SCPD at {Url}")]
    private static partial void LogScpdReadFailed(ILogger logger, Exception exception, string url);
}
