using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.UniFi;

public sealed class UniFiPlugin : IReevePlugin, IDiscoveryProvider
{
    public const string ControllerUrlKey = "ControllerUrl";

    private readonly Guid instanceId;
    private readonly IReadOnlyDictionary<string, string> config;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;

    private volatile DiscoveryOutcome? lastScan;

    public UniFiPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.config = config;
        this.host = host;
        this.logger = host.Logger;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth()
    {
        var configured = config.TryGetValue(ControllerUrlKey, out var url) && !string.IsNullOrWhiteSpace(url)
            && config.TryGetValue("ApiKey", out var key) && !string.IsNullOrWhiteSpace(key);
        if (!configured)
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, "Controller URL and API key are not configured.", DateTimeOffset.UtcNow);

        var scan = lastScan;
        if (scan is { Succeeded: false })
            return new PluginHealthReport(PluginHealthStatus.Degraded, scan.Message, DateTimeOffset.UtcNow);

        return new PluginHealthReport(PluginHealthStatus.Healthy, scan?.Message ?? "UniFi discovery plugin is configured.", DateTimeOffset.UtcNow);
    }

    private sealed record DiscoveryOutcome(bool Succeeded, string Message);

    private static string SummarizeError(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException is not null) inner = inner.InnerException;
        return inner.Message;
    }

    public string ProviderType => "unifi";

    public async Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct)
    {
        var controllerUrl = config.GetValueOrDefault(ControllerUrlKey);
        var apiKey = config.GetValueOrDefault("ApiKey");
        if (string.IsNullOrWhiteSpace(controllerUrl) || string.IsNullOrWhiteSpace(apiKey))
            return Array.Empty<DiscoveredCandidate>();

        if (!TryParseControllerUri(controllerUrl, out var baseUri))
            return Array.Empty<DiscoveredCandidate>();

        var egress = host.TryGet<IHttpEgress>();
        if (egress is null)
        {
            logger.LogWarning("UniFi plugin {InstanceId}: 'http.outbound' not granted; skipping discovery.", instanceId);
            lastScan = new DiscoveryOutcome(false, "The 'http.outbound' permission is not granted, so the controller cannot be reached.");
            return Array.Empty<DiscoveredCandidate>();
        }

        using var http = egress.CreateHttpClient(BuildOptions(baseUri.Host));
        if (http.MaxResponseContentBufferSize > MaxResponseBytes) http.MaxResponseContentBufferSize = MaxResponseBytes;
        http.DefaultRequestHeaders.Add("X-API-KEY", apiKey);
        http.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

        var baseUrl = controllerUrl.TrimEnd('/') + "/proxy/network/integration/v1";
        var siteName = config.GetValueOrDefault("Site");
        if (string.IsNullOrWhiteSpace(siteName)) siteName = "default";

        var siteId = await ResolveSiteForScanAsync(http, baseUrl, siteName, baseUri.Host, ct);
        if (siteId is null)
            return Array.Empty<DiscoveredCandidate>();

        var (results, fetchError) = await ScanClientsAsync(http, baseUrl, siteId, baseUri.Host, ct);

        lastScan = results.Count == 0 && fetchError is not null
            ? new DiscoveryOutcome(false, fetchError)
            : new DiscoveryOutcome(true, $"Discovered {results.Count} client(s) from the UniFi controller at {baseUri.Host}.");
        return results;
    }

    private bool TryParseControllerUri(string controllerUrl, out Uri baseUri)
    {
        if (Uri.TryCreate(controllerUrl, UriKind.Absolute, out var parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            baseUri = parsed;
            return true;
        }

        baseUri = null!;
        logger.LogWarning("UniFi plugin {InstanceId}: ControllerUrl '{Url}' is not a valid absolute http(s) URL; skipping discovery.", instanceId, controllerUrl);
        lastScan = new DiscoveryOutcome(false, $"Controller URL '{controllerUrl}' is not a valid absolute http(s) URL.");
        return false;
    }

    private async Task<string?> ResolveSiteForScanAsync(HttpClient http, string baseUrl, string siteName, string controllerHost, CancellationToken ct)
    {
        string? siteId;
        try { siteId = await ResolveSiteIdAsync(http, baseUrl, siteName, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "UniFi plugin {InstanceId}: failed to resolve site.", instanceId);
            lastScan = new DiscoveryOutcome(false, $"Cannot reach the UniFi controller at {controllerHost}: {SummarizeError(ex)}");
            return null;
        }
        if (siteId is null)
            lastScan = new DiscoveryOutcome(false, $"The UniFi controller at {controllerHost} returned no sites.");
        return siteId;
    }

    private const int PageLimit = 100;
    private const int MaxPages = 100;

    private readonly record struct ClientPage(JsonDocument? Document, string? Error);

    private async Task<(List<DiscoveredCandidate> Results, string? FetchError)> ScanClientsAsync(
        HttpClient http, string baseUrl, string siteId, string controllerHost, CancellationToken ct)
    {
        var results = new List<DiscoveredCandidate>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            if (ct.IsCancellationRequested) break;
            var fetched = await FetchClientPageAsync(http, $"{baseUrl}/sites/{Uri.EscapeDataString(siteId)}/clients?offset={offset}&limit={PageLimit}", controllerHost, ct);
            if (fetched.Document is not { } doc) return (results, fetched.Error);

            using (doc)
            {
                if (!ReadClientPage(doc, results, ref offset)) break;
            }
        }

        return (results, null);
    }

    private async Task<ClientPage> FetchClientPageAsync(HttpClient http, string url, string controllerHost, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                logger.LogWarning("UniFi plugin {InstanceId}: clients page returned HTTP {Status}.", instanceId, (int)resp.StatusCode);
                return new ClientPage(null, $"The UniFi controller at {controllerHost} returned HTTP {(int)resp.StatusCode} for the client list (check the API key).");
            }
            return new ClientPage(JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct)), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new ClientPage(null, null); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "UniFi plugin {InstanceId}: clients fetch failed.", instanceId);
            return new ClientPage(null, $"Cannot list clients from the UniFi controller at {controllerHost}: {SummarizeError(ex)}");
        }
    }

    private bool ReadClientPage(JsonDocument doc, List<DiscoveredCandidate> results, ref int offset)
    {
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return false;
        // A page holds at most what was asked for, and the scan at most MaxClients; a controller that sends
        // more does not get the rest read.
        var batch = 0;
        foreach (var client in data.EnumerateArray())
        {
            if (batch == PageLimit || results.Count >= MaxClients) break;
            batch++;
            var candidate = MapClient(client);
            if (candidate is not null) results.Add(candidate);
        }
        if (batch == 0) return false;
        if (results.Count >= MaxClients)
        {
            logger.LogWarning("UniFi plugin {InstanceId}: the controller lists more than {Max} clients; only the first {Offered} are offered.", instanceId, MaxClients, MaxClients);
            return false;
        }
        offset += batch;
        var total = doc.RootElement.TryGetProperty("totalCount", out var tc) && tc.ValueKind == JsonValueKind.Number
            && tc.TryGetInt32(out var t) ? t : 0;
        return !(total > 0 ? offset >= total : batch < PageLimit);
    }

    // The controller (or anything on the path to an http:// controller) chooses how much it sends; never buffer more
    // than this per response, and never raise a lower cap the host already set.
    internal const long MaxResponseBytes = 8 * 1024 * 1024;
    internal const int MaxClients = 10_000;

    private PluginHttpClientOptions BuildOptions(string pinnedHost)
    {
        var pin = config.GetValueOrDefault("PinnedCertSha256");
        if (string.IsNullOrWhiteSpace(pin)) return new PluginHttpClientOptions { Timeout = TimeSpan.FromSeconds(10) };
        return new PluginHttpClientOptions
        {
            Timeout = TimeSpan.FromSeconds(10),
            TrustedCertificates = new Dictionary<string, PluginTrustedCertificate>(StringComparer.OrdinalIgnoreCase)
            {
                [pinnedHost] = new PluginTrustedCertificate { Sha256Thumbprints = new[] { pin } },
            },
        };
    }

    private static async Task<string?> ResolveSiteIdAsync(HttpClient http, string baseUrl, string siteName, CancellationToken ct)
    {
        using var resp = await http.GetAsync($"{baseUrl}/sites", ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
        string? firstId = null;
        foreach (var site in data.EnumerateArray())
        {
            if (site.ValueKind != JsonValueKind.Object) continue;
            var id = site.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            if (string.IsNullOrEmpty(id)) continue;
            firstId ??= id;
            var name = site.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() : null;
            if (string.Equals(name, siteName, StringComparison.OrdinalIgnoreCase)) return id;
        }
        return firstId;
    }

    private static DiscoveredCandidate? MapClient(JsonElement client)
    {
        if (client.ValueKind != JsonValueKind.Object) return null;
        var mac = client.TryGetProperty("macAddress", out var macEl) && macEl.ValueKind == JsonValueKind.String ? macEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var meta = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["mac"] = mac,
            ["oui"] = UniFiOui.FromMac(mac),
        };
        if (client.TryGetProperty("ipAddress", out var ip) && ip.ValueKind == JsonValueKind.String) meta["ip"] = ip.GetString();
        if (client.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String) meta["hostname"] = name.GetString();
        if (client.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String) meta["connectionType"] = type.GetString();
        return new DiscoveredCandidate("unifi", mac, SuggestedPluginTypeId: null, meta);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
