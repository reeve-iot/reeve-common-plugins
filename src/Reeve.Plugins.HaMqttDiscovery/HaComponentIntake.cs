using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed partial class HaComponentIntake(
    Guid instanceId,
    HaCommandTopicPolicy? commandTopics,
    IPluginHostServices hostServices,
    HaIngestState ingest,
    HaChannelNumberStore channelNumbers,
    HaBrokerLink link,
    HaRetainedConfigBuffer retainedConfigs,
    MqttDeviceAvailability availability)
{
    private const int RoundsPerHandOver = 2;

    private readonly ILogger _logger = hostServices.Logger;

    public HaRefusedCommandTopicLog RefusedCommandTopics { get; } = new(instanceId, hostServices.Logger);

    public Task ProcessAsync(string componentType, string nodeId, string objectId, string payload, bool retained, CancellationToken cancellationToken) =>
        ProcessAsync(new HaBufferedConfig(componentType, nodeId, objectId, payload), retained, cancellationToken);

    public Task ProcessAsync(HaBufferedConfig config, bool retained, CancellationToken cancellationToken) =>
        ProcessAsync(config, retained, fromRetainedFlush: false, cancellationToken);

    public async Task ApplyRetainedAsync(string deviceId, HaBufferedConfig[] configs, CancellationToken cancellationToken)
    {
        channelNumbers.Numbers.AssignInitialSorted(deviceId, configs
            .Where(x => x.Type.Equals("switch", StringComparison.OrdinalIgnoreCase))
            .Select(x => (x.Object, HaDeviceRegistry.ChannelIdentity(HaComponentConfig.Parse(x.Type, x.Node, x.Object, x.Payload)!))));
        foreach (var config in configs)
            await ProcessAsync(config, retained: false, fromRetainedFlush: true, cancellationToken);
        if (configs.Length == 0) ingest.Registry.OweRemovalOnceGone(deviceId);
    }

    public async Task PublishRetainedAsync(string deviceId, CancellationToken cancellationToken)
    {
        try
        {
            await channelNumbers.SaveForFlushedDeviceAsync(deviceId, IsBuilt, cancellationToken);
        }
        finally
        {
            RefuseRenumberedDevices();
        }
        await UnsubscribeDroppedTopicsAsync(cancellationToken);
        await PublishCurrentAsync(ingest.Registry, deviceId, numbersSaved: true, cancellationToken);
    }

    private async Task PublishOrRetryAsync(HaDeviceRegistry registry, string deviceId, CancellationToken cancellationToken)
    {
        try
        {
            await PublishCurrentAsync(registry, deviceId, numbersSaved: false, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "[HaDiscovery:{Id}] Failed to publish device {DeviceId}; it is published again later.", instanceId, HaLogText.Safe(deviceId));
            retainedConfigs.HoldUntilPublished(deviceId);
        }
    }

    private async Task PublishCurrentAsync(HaDeviceRegistry registry, string deviceId, bool numbersSaved, CancellationToken cancellationToken)
    {
        if (!registry.HandOvers.TryBeginOrLeaveToHolder(deviceId)) return;
        try
        {
            for (var round = 1; round <= RoundsPerHandOver; round++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await HandOverAsync(registry, deviceId, numbersSaved, cancellationToken);
                if (registry.HandOvers.TryEnd(deviceId)) return;
            }
        }
        catch
        {
            if (registry.HandOvers.AbandonAndTellWhetherOthersRelyOnIt(deviceId))
                retainedConfigs.HoldUntilPublished(deviceId);
            throw;
        }
        registry.HandOvers.AbandonAndTellWhetherOthersRelyOnIt(deviceId);
        retainedConfigs.HoldUntilPublished(deviceId);
    }

    private async Task HandOverAsync(HaDeviceRegistry registry, string deviceId, bool numbersSaved, CancellationToken cancellationToken)
    {
        if (channelNumbers.IsRenumbered(deviceId)) return;
        if (registry.TryGetDiscoveredDevice(deviceId, out var current) && current is not null)
        {
            if (!numbersSaved && channelNumbers.HasUnsavedNumbers(deviceId)) return;
            registry.OweRemovalOnceGone(deviceId);
            await hostServices.DeviceEvents.DeviceDiscoveredAsync(current, cancellationToken);
            await availability.KeepOfflineAsync(deviceId, isLiveMessage: false, cancellationToken);
        }
        else if (registry.OwesRemoval(deviceId))
        {
            var isQueued = retainedConfigs.HasQueued(deviceId);
            var isMoving = retainedConfigs.IsMoving(deviceId);
            if (isQueued || IsBuilt(deviceId))
            {
                retainedConfigs.HoldUntilPublished(deviceId);
                return;
            }
            if (!isMoving) await hostServices.DeviceEvents.DeviceRemovedAsync(deviceId, cancellationToken);
            availability.Forget(deviceId);
            registry.SettleRemoval(deviceId);
        }
    }

    public static bool IsRemoval(string payload) =>
        string.IsNullOrWhiteSpace(payload) || payload.Trim() == "{}" || payload.Trim() == "null";

    private async Task ProcessAsync(HaBufferedConfig config, bool retained, bool fromRetainedFlush, CancellationToken cancellationToken)
    {
        if (ingest.Stopped) return;
        if (IsRemoval(config.Payload))
        {
            await RemoveAsync(config, cancellationToken);
            return;
        }
        if (HaDiscoveryPayload.IsMigrationMarker(config.Payload))
        {
            await GiveUpTopicAsync(config, cancellationToken);
            return;
        }

        if (Read(config) is not { } component) return;
        if (channelNumbers.IsRenumbered(component.DeviceSourceId!)) return;
        LogComponentDiscovered(_logger, instanceId, config.Type, component.DeviceSourceId, component.Name);
        if (retainedConfigs.Defer(component.DeviceSourceId!, config, retained, fromRetainedFlush)) return;
        await RegisterAsync(component, config, fromRetainedFlush, cancellationToken);
    }

    private async Task RemoveAsync(HaBufferedConfig config, CancellationToken cancellationToken)
    {
        retainedConfigs.ForgetRemovedComponent(config, isMoving: false);
        var registry = ingest.Registry;
        await PublishRemovalAsync(registry, registry.RemoveComponent(config.Type, config.Node, config.Object, config.Topic), config, cancellationToken);
    }

    private async Task GiveUpTopicAsync(HaBufferedConfig config, CancellationToken cancellationToken)
    {
        retainedConfigs.ForgetRemovedComponent(config, isMoving: true);
        var registry = ingest.Registry;
        await PublishRemovalAsync(registry, registry.GiveUpTopic(config.Type, config.Node, config.Object, config.Topic), config, cancellationToken);
    }

    private async Task PublishRemovalAsync(HaDeviceRegistry registry, HaDeviceRegistry.RemovalResult removal, HaBufferedConfig config, CancellationToken cancellationToken)
    {
        if (removal.RemovedDeviceSourceId is { } gone)
        {
            registry.OweRemovalOnceGone(gone);
            channelNumbers.StopAwaitingSave(gone);
        }
        if (!removal.WasRemoved) return;

        await SubscribeNewTopicsAsync(removal.NewTopics ?? [], cancellationToken);
        await UnsubscribeDroppedTopicsAsync(cancellationToken);
        if (removal.RemovedDeviceSourceId != null)
        {
            LogComponentRemovedWithDevice(_logger, instanceId, config.Type, config.Object, removal.RemovedDeviceSourceId);
            ingest.DeviceStates.TryRemove(removal.RemovedDeviceSourceId, out _);
            await PublishOrRetryAsync(registry, removal.RemovedDeviceSourceId, cancellationToken);
        }
        else if (removal.UpdatedDevice != null)
        {
            LogComponentRemovedDeviceUpdated(_logger, instanceId, config.Type, config.Object, removal.UpdatedDevice.SourceId);
            var saved = await TrySaveBeforeRemovalAsync(removal.UpdatedDevice.SourceId, config, cancellationToken);
            await UnsubscribeDroppedTopicsAsync(cancellationToken);
            if (saved) await PublishOrRetryAsync(registry, removal.UpdatedDevice.SourceId, cancellationToken);
        }
    }

    private async Task<bool> TrySaveBeforeRemovalAsync(string deviceId, HaBufferedConfig config, CancellationToken cancellationToken)
    {
        if (!channelNumbers.HasUnsavedNumbers(deviceId)) return true;
        try
        {
            await channelNumbers.PersistAsync(IsBuilt, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[HaDiscovery:{Id}] Could not save the channel numbers of device {DeviceId}, so the removal of {ComponentType}/{ObjectId} is published with the device once they are saved.",
                instanceId, HaLogText.Safe(deviceId), HaLogText.Safe(config.Type), HaLogText.Safe(config.Object));
            channelNumbers.AwaitSave(deviceId);
            return false;
        }
        finally
        {
            RefuseRenumberedDevices();
        }
    }

    private HaComponentConfig? Read(HaBufferedConfig config)
    {
        var component = HaComponentConfig.Parse(config.Type, config.Node, config.Object, config.Payload, commandTopics);
        component?.DiscoveryTopic = config.Topic;
        if (component is null)
        {
            _logger.LogWarning("[HaDiscovery:{Id}] Failed to parse discovery config for {ComponentType}/{NodeId}/{ObjectId}.",
                instanceId, HaLogText.Safe(config.Type), HaLogText.Safe(config.Node), HaLogText.Safe(config.Object));
            return null;
        }
        if (component.ComponentType == "light" && string.Equals(component.Schema, "template", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("[HaDiscovery:{Id}] Skipped light {NodeId}/{ObjectId}: the template light schema is not supported.",
                instanceId, HaLogText.Safe(config.Node), HaLogText.Safe(config.Object));
            return null;
        }
        return component;
    }

    private async Task RegisterAsync(HaComponentConfig component, HaBufferedConfig config, bool fromRetainedFlush, CancellationToken cancellationToken)
    {
        var registry = ingest.Registry;
        var result = registry.AddOrUpdate(component);
        if (result is null)
        {
            _logger.LogWarning("[HaDiscovery:{Id}] Ignored {ComponentType}/{ObjectId} of {DeviceId}: a device may have at most {PerDevice} components and an instance at most {Total}.",
                instanceId, HaLogText.Safe(config.Type), HaLogText.Safe(config.Object), HaLogText.Safe(component.DeviceSourceId),
                HaDeviceRegistry.MaxComponentsPerDevice, HaDeviceRegistry.MaxComponents);
            return;
        }
        if (fromRetainedFlush && retainedConfigs.WasRemoved(result.DeviceSourceId, config))
        {
            var undone = registry.RemoveComponent(config.Type, config.Node, config.Object, config.Topic);
            if (undone.RemovedDeviceSourceId is { } gone) registry.OweRemovalOnceGone(gone);
            await SubscribeNewTopicsAsync(undone.NewTopics ?? [], cancellationToken);
            await UnsubscribeDroppedTopicsAsync(cancellationToken);
            return;
        }
        if (channelNumbers.IsRenumbered(result.DeviceSourceId))
        {
            ingest.Registry.Remove(result.DeviceSourceId);
            await UnsubscribeDroppedTopicsAsync(cancellationToken);
            return;
        }
        retainedConfigs.EndMove(result.DeviceSourceId);
        ReportRefusals(component, result, config);
        await SubscribeNewTopicsAsync(result.NewTopics, cancellationToken);
        await UnsubscribeDroppedTopicsAsync(cancellationToken);

        if (fromRetainedFlush) return;
        if (channelNumbers.HasUnsavedNumbers(result.DeviceSourceId))
        {
            var saved = await TrySaveChannelNumbersAsync(component, config, cancellationToken);
            await UnsubscribeDroppedTopicsAsync(cancellationToken);
            if (!saved) return;
        }
        await PublishOrRetryAsync(registry, result.DeviceSourceId, cancellationToken);
    }

    private void ReportRefusals(HaComponentConfig component, HaDeviceRegistry.RegistrationResult result, HaBufferedConfig config)
    {
        foreach (var refusedTopic in result.RefusedTopics ?? [])
        {
            _logger.LogWarning("[HaDiscovery:{Id}] {ComponentType}/{ObjectId} of {DeviceId}: the topic {Topic} is not subscribed to, because it holds an MQTT wildcard, starts with $ or is a discovery config topic.",
                instanceId, HaLogText.Safe(config.Type), HaLogText.Safe(config.Object), HaLogText.Safe(result.DeviceSourceId), HaLogText.Safe(refusedTopic));
        }
        foreach (var refused in component.RefusedCommandTopics)
            RefusedCommandTopics.Record(config.Type, config.Object, result.DeviceSourceId, refused);
        foreach (var refused in result.RefusedTemplates)
        {
            _logger.LogWarning("[HaDiscovery:{Id}] {ComponentType}/{ObjectId} of {DeviceId}: the template {Template} is not supported, so the value it covers is not read or sent.",
                instanceId, HaLogText.Safe(config.Type), HaLogText.Safe(config.Object), HaLogText.Safe(result.DeviceSourceId), HaLogText.Safe(refused));
        }
    }

    private async Task SubscribeNewTopicsAsync(IReadOnlyList<string> newTopics, CancellationToken cancellationToken)
    {
        if (newTopics.Count == 0 || link.Connection is not { } connection) return;
        foreach (var newTopic in newTopics)
        {
            var isAvailabilityTopic = ingest.Registry.TryGetAvailabilityEntry(newTopic, out _);
            await link.SubscribeDeviceTopicAsync(connection, newTopic, isAvailabilityTopic, cancellationToken);
        }
    }

    private async Task UnsubscribeDroppedTopicsAsync(CancellationToken cancellationToken)
    {
        var dropped = ingest.Registry.DrainDroppedTopics();
        if (dropped.Count == 0) return;
        await link.UnsubscribeAsync(dropped, cancellationToken);
    }

    private async Task<bool> TrySaveChannelNumbersAsync(HaComponentConfig component, HaBufferedConfig config, CancellationToken cancellationToken)
    {
        try
        {
            await channelNumbers.PersistAsync(IsBuilt, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[HaDiscovery:{Id}] Could not save the channel numbers of device {DeviceId}; it is published once they are saved.", instanceId, component.DeviceSourceId);
            channelNumbers.AwaitSave(component.DeviceSourceId!);
            retainedConfigs.HoldUntilChannelNumbersSaved(component.DeviceSourceId!, config);
            return false;
        }
        finally
        {
            RefuseRenumberedDevices();
        }
    }

    private bool IsBuilt(string deviceId) => ingest.Registry.TryGetDiscoveredDevice(deviceId, out _);

    private void RefuseRenumberedDevices()
    {
        foreach (var deviceId in channelNumbers.TakeRenumberedToRefuse())
        {
            ingest.Registry.Remove(deviceId);
            ingest.Registry.SettleRemoval(deviceId);
            ingest.DeviceStates.TryRemove(deviceId, out _);
            LogRenumberedDeviceRefused(_logger, instanceId, HaLogText.Safe(deviceId));
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "[HaDiscovery:{Id}] Another writer of the channel map saved numbers that renumber channels of device {DeviceId} after it was built, so it is no longer published, ingested or commanded. Restart the instance to rebuild it from the saved numbers.")]
    private static partial void LogRenumberedDeviceRefused(ILogger logger, Guid id, string deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[HaDiscovery:{Id}] Removed HA component {ComponentType}/{ObjectId}. Full device removed: {DeviceId}.")]
    private static partial void LogComponentRemovedWithDevice(ILogger logger, Guid id, string componentType, string objectId, string deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[HaDiscovery:{Id}] Removed HA component {ComponentType}/{ObjectId}. Device updated: {DeviceId}.")]
    private static partial void LogComponentRemovedDeviceUpdated(ILogger logger, Guid id, string componentType, string objectId, string deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[HaDiscovery:{Id}] Discovered HA component {ComponentType} for device {DeviceId} ({Name}).")]
    private static partial void LogComponentDiscovered(ILogger logger, Guid id, string componentType, string? deviceId, string? name);
}
