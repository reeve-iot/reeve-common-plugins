using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal sealed class Zigbee2MqttStateReporter(
    IPluginHostServices hostServices, Zigbee2MqttDeviceInventory inventory, MqttDeviceAvailability availability)
{
    public async Task ReportStateAsync(string friendlyName, string payload, bool retained, CancellationToken cancellationToken)
    {
        if (inventory.TryGetDiscoveredDevice(friendlyName, out var discovered))
        {
            if (discovered is DiscoveredSceneControllerDevice sceneController)
            {
                if (!retained)
                    await ReportSceneControllerActionAsync(sceneController, payload, cancellationToken);
                return;
            }

            var canonical = Zigbee2MqttStateParser.Parse(
                discovered,
                id: Guid.Empty,
                sourceId: discovered.SourceId,
                friendlyName: friendlyName,
                rawPayload: payload,
                online: true,
                lastUpdateUtc: Zigbee2MqttPayloads.TryParseLastSeen(payload));

            if (canonical is not null)
            {
                await hostServices.DeviceEvents.DeviceStateChangedAsync(discovered.SourceId, canonical, payload, cancellationToken);
                await availability.KeepOfflineAsync(discovered.SourceId, isLiveMessage: !retained, cancellationToken);
                return;
            }
        }

        var sourceId = inventory.ResolveDeviceSourceId(friendlyName);
        await hostServices.DeviceEvents.DeviceStateChangedAsync(sourceId, payload, cancellationToken);
        await availability.KeepOfflineAsync(sourceId, isLiveMessage: !retained, cancellationToken);
    }

    public Task ReportAvailabilityAsync(string friendlyName, string payload, bool retained, CancellationToken cancellationToken)
    {
        var sourceId = inventory.ResolveDeviceSourceId(friendlyName);
        if (!string.IsNullOrWhiteSpace(payload))
            return availability.ReportAsync(sourceId, Zigbee2MqttPayloads.ParseOnline(payload), isLiveMessage: !retained, cancellationToken);

        availability.Forget(sourceId);
        return Task.CompletedTask;
    }

    private async Task ReportSceneControllerActionAsync(
        DiscoveredSceneControllerDevice discovered,
        string payload,
        CancellationToken cancellationToken)
    {
        string? actionValue = null;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("action", out var actionEl))
            {
                actionValue = actionEl.ValueKind == JsonValueKind.String ? actionEl.GetString() : null;
            }
        }
        catch (JsonException)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(actionValue))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var (eventType, eventPayload) = Zigbee2MqttPayloads.MapZ2MActionToEvent(actionValue);

        var @event = new Reeve.Contracts.DeviceEventOccurredEvent(
            DeviceId: Guid.Empty,
            EventType: eventType,
            Payload: eventPayload,
            OccurredAtUtc: now);

        await hostServices.DeviceEvents.DeviceEventOccurredAsync(discovered.SourceId, @event, rawPayload: payload, observedAtUtc: Zigbee2MqttPayloads.TryParseLastSeen(payload), cancellationToken: cancellationToken);
    }
}
