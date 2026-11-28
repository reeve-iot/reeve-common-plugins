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

        foreach (var result in results)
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

        logger.LogInformation("Discovered ESPHome device: {Name} at {IP}:{Port}", host.DisplayName, ip, port);

        var properties = service?.Properties.FirstOrDefault() ?? new Dictionary<string, string>();

        properties.TryGetValue("mac", out var mac);
        properties.TryGetValue("version", out var version);
        properties.TryGetValue("platform", out var platform);
        properties.TryGetValue("board", out var board);

        var sourceId = mac ?? host.DisplayName;
        var name = host.DisplayName;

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

    internal static bool AdvertisesApiEncryption(IReadOnlyDictionary<string, string> txt) =>
        txt.Any(pair => string.Equals(pair.Key, "api_encryption", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(pair.Value));
}

public sealed record DiscoveredNode(string SourceId, string Host, int Port, string Name, bool ApiEncryptionAdvertised);
