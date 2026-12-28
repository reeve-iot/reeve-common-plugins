using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed class HaTopicRouter(
    Guid instanceId,
    string discoveryPrefix,
    ILogger logger,
    HaIngestState ingest,
    HaStateReporter states,
    HaDeviceConfigIntake devices,
    HaComponentIntake components)
{
    private const string DeviceDiscoveryType = "device";

    public async Task RouteAsync(string topic, string payload, bool retained, CancellationToken cancellationToken)
    {
        var receivedAtUtc = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(topic)) return;
        var isDeviceTopic = false;
        if (ingest.Registry.TryGetAvailabilityEntry(topic, out _))
        {
            isDeviceTopic = true;
            await states.ReportAvailabilityAsync(topic, payload, retained, cancellationToken);
        }

        if (ingest.Registry.TryGetStateEntries(topic, out var stateEntries))
        {
            isDeviceTopic = true;
            await states.ReportStateAsync(stateEntries, payload, receivedAtUtc, retained, cancellationToken);
        }

        if (!isDeviceTopic && IsDiscoveryTopic(topic, out var componentType, out var nodeId, out var objectId))
            await RouteDiscoveryAsync(topic, componentType, nodeId, objectId, payload, retained, cancellationToken);
    }

    private async Task RouteDiscoveryAsync(string topic, string componentType, string nodeId, string objectId, string payload, bool retained, CancellationToken cancellationToken)
    {
        var isDevice = string.Equals(componentType, DeviceDiscoveryType, StringComparison.OrdinalIgnoreCase);
        var limit = isDevice ? HaDiscoveryPayload.MaxPayloadChars : HaDiscoveryPayload.MaxComponentConfigChars;
        if (payload.Length > limit)
        {
            logger.LogWarning("[HaDiscovery:{Id}] Ignored the discovery config on {Topic}: it is {Length} characters long, over the limit of {Limit}.",
                instanceId, HaLogText.Safe(topic), payload.Length, limit);
            return;
        }
        if (isDevice)
            await devices.ProcessAsync(nodeId, objectId, payload, retained, cancellationToken);
        else
            await components.ProcessAsync(componentType, nodeId, objectId, payload, retained, cancellationToken);
    }

    private bool IsDiscoveryTopic(string topic, out string componentType, out string nodeId, out string objectId)
    {
        componentType = string.Empty;
        nodeId = string.Empty;
        objectId = string.Empty;

        if (!topic.StartsWith(discoveryPrefix + "/", StringComparison.OrdinalIgnoreCase))
            return false;

        var segments = topic[(discoveryPrefix.Length + 1)..].Split('/');

        if (segments.Length == 3 && string.Equals(segments[2], "config", StringComparison.OrdinalIgnoreCase))
        {
            componentType = segments[0];
            objectId = segments[1];
            return true;
        }

        if (segments.Length == 4 && string.Equals(segments[3], "config", StringComparison.OrdinalIgnoreCase))
        {
            componentType = segments[0];
            nodeId = segments[1];
            objectId = segments[2];
            return true;
        }

        return false;
    }
}
