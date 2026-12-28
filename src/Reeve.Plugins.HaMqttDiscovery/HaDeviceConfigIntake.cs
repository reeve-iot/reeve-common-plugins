using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed class HaDeviceConfigIntake(Guid instanceId, ILogger logger, HaIngestState ingest, HaComponentIntake componentIntake)
{
    /// <summary>
    /// The most device-discovery configs an instance remembers. Only each config's component platforms and ids are
    /// kept, which is all that is needed to tell which components a later config of the device dropped.
    /// </summary>
    public const int MaxDeviceConfigs = 4096;

    private readonly Dictionary<string, IReadOnlyList<HaDeviceComponent>> _deviceComponents = new(StringComparer.OrdinalIgnoreCase);

    public void Forget()
    {
        lock (_deviceComponents)
            _deviceComponents.Clear();
    }

    public async Task ProcessAsync(string nodeId, string objectId, string payload, bool retained, CancellationToken cancellationToken)
    {
        if (ingest.Stopped) return;
        var topic = HaDiscoveryTopic.OfDevice(nodeId, objectId);
        if (Split(nodeId, objectId, payload) is not { } components) return;
        if (Remember(topic, components, nodeId, objectId) is not { } previous) return;

        var current = components.Where(component => component.Config is not null)
            .Select(ComponentIdentity)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var component in components.Where(component => component.Config is not null))
            await componentIntake.ProcessAsync(ConfigOf(component, component.Config!), retained, cancellationToken);
        var farewell = HaDiscoveryPayload.IsMigrationMarker(payload) ? payload : string.Empty;
        foreach (var gone in previous.Where(old => !current.Contains(ComponentIdentity(old))))
            await componentIntake.ProcessAsync(ConfigOf(gone, farewell), retained, cancellationToken);

        HaBufferedConfig ConfigOf(HaDeviceComponent component, string config) =>
            new(component.Platform, string.IsNullOrEmpty(nodeId) ? objectId : $"{nodeId}_{objectId}", component.Id, config, topic);
    }

    private IReadOnlyList<HaDeviceComponent>? Split(string nodeId, string objectId, string payload)
    {
        if (HaComponentIntake.IsRemoval(payload) || HaDiscoveryPayload.IsMigrationMarker(payload))
            return [];
        if (HaDiscoveryPayload.SplitDevice(payload, out var refusal) is { } split)
            return split;
        if (refusal is not null)
            logger.LogWarning("[HaDiscovery:{Id}] Ignored device discovery config {NodeId}/{ObjectId}: {Refusal}.",
                instanceId, HaLogText.Safe(nodeId), HaLogText.Safe(objectId), refusal);
        else
            logger.LogWarning("[HaDiscovery:{Id}] Failed to parse device discovery config {NodeId}/{ObjectId}: it needs a 'cmps' map whose components each name their platform.",
                instanceId, HaLogText.Safe(nodeId), HaLogText.Safe(objectId));
        return null;
    }

    private IReadOnlyList<HaDeviceComponent>? Remember(string topic, IReadOnlyList<HaDeviceComponent> components, string nodeId, string objectId)
    {
        lock (_deviceComponents)
        {
            var previous = _deviceComponents.GetValueOrDefault(topic) ?? [];
            var kept = components.Where(component => component.Config is not null)
                .Select(component => component with { Config = null })
                .ToList();
            if (kept.Count > 0 && previous.Count == 0 && _deviceComponents.Count >= MaxDeviceConfigs)
            {
                logger.LogWarning("[HaDiscovery:{Id}] Ignored device discovery config {NodeId}/{ObjectId}: an instance tracks at most {Limit} device configs.",
                    instanceId, HaLogText.Safe(nodeId), HaLogText.Safe(objectId), MaxDeviceConfigs);
                return null;
            }
            if (kept.Count > 0) _deviceComponents[topic] = kept;
            else _deviceComponents.Remove(topic);
            return previous;
        }
    }

    private static string ComponentIdentity(HaDeviceComponent component) => $"{component.Platform}\n{component.Id}";
}
