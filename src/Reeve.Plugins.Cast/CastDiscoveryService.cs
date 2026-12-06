using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Zeroconf;

namespace Reeve.Plugins.Cast;

internal sealed partial class CastDiscoveryService
{
    private const string ServiceType = "_googlecast._tcp.local.";
    private readonly ILogger logger;

    public event Func<string, string, int, string, Task>? OnDeviceDiscovered;

    public CastDiscoveryService(IPluginHostServices host)
    {
        logger = host.Logger;
    }

    public async Task DiscoverAsync(CancellationToken ct)
    {
        LogStartingDiscovery(logger, ServiceType);

        var results = await ZeroconfResolver.ResolveAsync(ServiceType, cancellationToken: ct);

        foreach (var r in results)
        {
            try
            {
                await ProcessResultAsync(r);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[Cast] Failed to process discovery result for {Name}", r.DisplayName);
            }
        }
    }

    private async Task ProcessResultAsync(IZeroconfHost r)
    {
        if (!r.Services.TryGetValue(ServiceType, out var svc)) return;

        var props = (svc.Properties.Count > 0 ? svc.Properties[0] : null)
                    ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        props.TryGetValue("id", out var id);
        props.TryGetValue("fn", out var fn);

        var sourceId = id ?? r.DisplayName;
        var friendlyName = fn ?? r.DisplayName;
        var host = r.IPAddress;
        var port = svc.Port == 0 ? 8009 : svc.Port;

        LogDiscoveredDevice(logger, friendlyName, sourceId, host, port);

        if (OnDeviceDiscovered is not null)
            await OnDeviceDiscovered(sourceId, host, port, friendlyName);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[Cast] Starting mDNS discovery for {ServiceType}")]
    private static partial void LogStartingDiscovery(ILogger logger, string serviceType);

    [LoggerMessage(Level = LogLevel.Information, Message = "[Cast] Discovered device '{Name}' ({SourceId}) at {Host}:{Port}")]
    private static partial void LogDiscoveredDevice(ILogger logger, string name, string sourceId, string host, int port);
}
