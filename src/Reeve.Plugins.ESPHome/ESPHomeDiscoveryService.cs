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

        logger.LogInformation("Discovered ESPHome device: {Name} at {IP}:{Port}", SanitizeName(host.DisplayName), ip, port);

        var properties = service?.Properties.FirstOrDefault() ?? new Dictionary<string, string>();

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

    internal static string SourceIdOf(string? mac, string displayName)
    {
        if (mac is { Length: 12 } && mac.All(char.IsAsciiHexDigit))
        {
            return mac.ToLowerInvariant();
        }

        return SanitizeName(displayName);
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
