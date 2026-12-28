using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal sealed class Zigbee2MqttTopicRouter(
    Zigbee2MqttSettings settings,
    Zigbee2MqttDeviceInventory inventory,
    Zigbee2MqttStateReporter reporter,
    Zigbee2MqttBridgeHealth bridgeHealth,
    MqttDeviceAvailability availability)
{
    private const string AvailabilitySuffix = "/availability";

    private enum TopicKind
    {
        None,
        BridgeState,
        BridgeDevices,
        BridgeEvent,
        DeviceRemoveResponse,
        DeviceState,
        DeviceAvailability,
    }

    public async Task RouteAsync(string topic, string payload, bool retained, CancellationToken cancellationToken)
    {
        var (kind, friendlyName) = Classify(topic);
        switch (kind)
        {
            case TopicKind.BridgeState:
                await ProcessBridgeStateAsync(payload, cancellationToken);
                break;
            case TopicKind.BridgeDevices:
                await inventory.ProcessBridgeDevicesAsync(payload, cancellationToken);
                break;
            case TopicKind.BridgeEvent:
                inventory.ProcessBridgeEvent(payload);
                break;
            case TopicKind.DeviceRemoveResponse:
                await inventory.ProcessDeviceRemoveResponseAsync(payload, cancellationToken);
                break;
            case TopicKind.DeviceState:
                await reporter.ReportStateAsync(friendlyName!, payload, retained, cancellationToken);
                break;
            case TopicKind.DeviceAvailability:
                await reporter.ReportAvailabilityAsync(friendlyName!, payload, retained, cancellationToken);
                break;
        }
    }

    private (TopicKind Kind, string? FriendlyName) Classify(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic))
        {
            return (TopicKind.None, null);
        }

        var topicSpan = topic.AsSpan().Trim('/');
        var prefix = settings.TopicPrefix.AsSpan();
        if (!topicSpan.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || topicSpan.Length <= prefix.Length || topicSpan[prefix.Length] != '/')
        {
            return (TopicKind.None, null);
        }

        var remainder = topicSpan[(prefix.Length + 1)..];
        if (remainder.StartsWith("bridge/", StringComparison.OrdinalIgnoreCase))
        {
            return (ClassifyBridgeTopic(remainder), null);
        }

        if (remainder.EndsWith("/set", StringComparison.OrdinalIgnoreCase) || remainder.EndsWith("/get", StringComparison.OrdinalIgnoreCase))
        {
            return (TopicKind.None, null);
        }

        return ClassifyDeviceTopic(remainder);
    }

    private static TopicKind ClassifyBridgeTopic(ReadOnlySpan<char> remainder)
    {
        if (remainder.Equals("bridge/state", StringComparison.OrdinalIgnoreCase)) return TopicKind.BridgeState;
        if (remainder.Equals("bridge/devices", StringComparison.OrdinalIgnoreCase)) return TopicKind.BridgeDevices;
        if (remainder.Equals("bridge/event", StringComparison.OrdinalIgnoreCase)) return TopicKind.BridgeEvent;
        if (remainder.Equals("bridge/response/device/remove", StringComparison.OrdinalIgnoreCase)) return TopicKind.DeviceRemoveResponse;
        return TopicKind.None;
    }

    private (TopicKind Kind, string? FriendlyName) ClassifyDeviceTopic(ReadOnlySpan<char> remainder)
    {
        var nameLookup = inventory.FriendlyNames.GetAlternateLookup<ReadOnlySpan<char>>();
        if (nameLookup.TryGetValue(remainder, out var friendlyName))
        {
            return (TopicKind.DeviceState, friendlyName);
        }

        if (!remainder.EndsWith(AvailabilitySuffix, StringComparison.OrdinalIgnoreCase))
        {
            return IsUnlistedDeviceName(remainder) ? (TopicKind.DeviceState, remainder.Trim().ToString()) : (TopicKind.None, null);
        }

        var availabilityOf = remainder[..^AvailabilitySuffix.Length];
        if (nameLookup.TryGetValue(availabilityOf, out friendlyName))
        {
            return (TopicKind.DeviceAvailability, friendlyName);
        }

        return IsUnlistedDeviceName(availabilityOf) ? (TopicKind.DeviceAvailability, availabilityOf.Trim().ToString()) : (TopicKind.None, null);
    }

    private static bool IsUnlistedDeviceName(ReadOnlySpan<char> name) =>
        !name.IsEmpty && !name.Contains('/') && !name.Trim().Equals("bridge", StringComparison.OrdinalIgnoreCase);

    private async Task ProcessBridgeStateAsync(string payload, CancellationToken cancellationToken)
    {
        var (isOnline, state) = Zigbee2MqttPayloads.ParseBridgeState(payload);
        bridgeHealth.Reported(isOnline, state);
        if (isOnline)
        {
            inventory.RequestRediscovery();
            await availability.BridgeRestoredAsync(cancellationToken);
        }
        else
        {
            await availability.BridgeLostAsync(cancellationToken);
        }
    }
}
