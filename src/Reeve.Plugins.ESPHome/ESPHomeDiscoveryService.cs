using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Zeroconf;

namespace Reeve.Plugins.ESPHome;

public sealed class ESPHomeDiscoveryService
{
    private const string ServiceType = "_esphomelib._tcp.local.";
    private readonly IPluginHostServices hostServices;
    private readonly ILogger logger;
    private readonly bool exportUnknownDevices;

    public event Func<DiscoveredNode, Task>? OnDeviceDiscovered;

    public ESPHomeDiscoveryService(IPluginHostServices hostServices, bool exportUnknownDevices = false)
    {
        this.hostServices = hostServices;
        this.logger = hostServices.Logger;
        this.exportUnknownDevices = exportUnknownDevices;
    }

    public async Task DiscoverAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Starting ESPHome mDNS discovery...");

        var results = await ZeroconfResolver.ResolveAsync(ServiceType, cancellationToken: cancellationToken);
        if (results.Count > MaxResultsPerScan)
        {
            logger.LogWarning("mDNS returned {Count} ESPHome nodes; only the first {Max} are processed.", results.Count, MaxResultsPerScan);
        }

        foreach (var result in results.Take(MaxResultsPerScan))
        {
            try
            {
                await ProcessDiscoveryResultAsync(result, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to process discovery result for {DisplayName}", result.DisplayName);
            }
        }
    }

    private async Task ProcessDiscoveryResultAsync(IZeroconfHost host, CancellationToken cancellationToken)
    {
        var ip = host.IPAddress;
        var port = 6053;

        if (host.Services.TryGetValue(ServiceType, out var service))
        {
            port = service.Port;
        }

        if (logger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Information))
        {
            logger.LogInformation("Discovered ESPHome device: {Name} at {IP}:{Port}", SanitizeName(host.DisplayName), ip, port);
        }

        var properties = (service?.Properties.Count > 0 ? service.Properties[0] : null) ?? new Dictionary<string, string>();

        properties.TryGetValue("mac", out var mac);
        properties.TryGetValue("version", out var version);
        properties.TryGetValue("platform", out var platform);
        properties.TryGetValue("board", out var board);

        var sourceId = SourceIdOf(mac, host.DisplayName);
        var name = SanitizeName(host.DisplayName);

        if (exportUnknownDevices)
        {
            var discovered = new DiscoveredUnknownDevice(
                sourceId,
                name,
                sourceId,
                new List<DiscoveredUnmappedProperty>
                {
                    new DiscoveredUnmappedProperty("Host", "IP Address", false, "text", ip),
                    new DiscoveredUnmappedProperty("Port", "API Port", false, "integer", port.ToString())
                });

            await hostServices.DeviceEvents.DeviceDiscoveredAsync(discovered, cancellationToken);
        }

        if (OnDeviceDiscovered != null)
        {
            await OnDeviceDiscovered(new DiscoveredNode(sourceId, ip, port, name, AdvertisesApiEncryption(properties)));
        }
    }

    internal const int MaxResultsPerScan = 256;
    private const int MaxNameLength = 64;

    // A MAC in any usual form (12 hex digits, optionally with ':' or '-' between bytes) is kept as advertised, so a
    // node keeps the id it had before. Anything else, which could carry '/' or '#' into derived source ids, falls back
    // to the sanitised display name.
    internal static string SourceIdOf(string? mac, string displayName) =>
        mac is not null && IsMac(mac) ? mac : SanitizeName(displayName);

    internal static bool IsMac(string value)
    {
        if (value.Length == 12) return value.All(char.IsAsciiHexDigit);
        if (value.Length != 17) return false;
        var separator = value[2];
        if (separator is not (':' or '-')) return false;
        for (var i = 0; i < value.Length; i++)
        {
            var ok = i % 3 == 2 ? value[i] == separator : char.IsAsciiHexDigit(value[i]);
            if (!ok) return false;
        }

        return true;
    }

    internal static string SanitizeName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "unnamed";
        var chars = name.Length > MaxNameLength ? name[..MaxNameLength].ToCharArray() : name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (chars[i] is '/' or '#' or '+' || char.IsControl(chars[i])) chars[i] = '_';
        }

        var sanitized = new string(chars).Trim();
        return sanitized is "" or "." or ".." ? "unnamed" : sanitized;
    }

    internal static bool AdvertisesApiEncryption(IReadOnlyDictionary<string, string> txt) =>
        txt.Any(pair => string.Equals(pair.Key, "api_encryption", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(pair.Value));
}

public sealed record DiscoveredNode(string SourceId, string Host, int Port, string Name, bool ApiEncryptionAdvertised);
