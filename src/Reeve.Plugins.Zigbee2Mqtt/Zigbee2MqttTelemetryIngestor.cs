using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Zigbee2Mqtt;

public sealed partial class Zigbee2MqttPlugin
{
    private static readonly string[] RawZ2MDeviceMetadataKeys =
        { "z2mDevice", "__z2mDevice", "device", "definition", "raw" };

    private readonly ConcurrentDictionary<Guid, byte> _degradedDiscoveryFidelityWarned = new();

    public Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        var payload = JsonSerializer.Serialize(message.Telemetry, Zigbee2MqttJson.Default.IDictionaryStringObject);
        return ProcessSerializedDeviceStateAsync(message.ExternalId, payload, cancellationToken);
    }

    public Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        var element = BuildZ2MDeviceElement(message);
        return ProcessSingleDiscoveredDeviceAsync(element, message.ExternalId, cancellationToken);
    }

    private async Task ProcessSerializedDeviceStateAsync(string externalId, string payload, CancellationToken cancellationToken)
    {
        await _ingestLock.WaitAsync(cancellationToken);
        try
        {
            await ProcessDeviceStateAsync(externalId, payload, retained: false, cancellationToken);
        }
        finally
        {
            _ingestLock.Release();
        }
    }

    private async Task ProcessSingleDiscoveredDeviceAsync(JsonNode element, string externalId, CancellationToken cancellationToken)
    {
        await _ingestLock.WaitAsync(cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(element.ToJsonString());
            var discovered = ParseTypedDiscoveredDevice(document.RootElement);
            if (discovered is null)
            {
                var sourceId = TryReadString(document.RootElement, "ieee_address") ?? externalId;
                if (sourceId is not null) Volatile.Read(ref _latestBridgeDevices).TryRemove(sourceId, out _);
                return;
            }

            Volatile.Read(ref _latestBridgeDevices)[discovered.SourceId] = discovered;

            var fingerprint = CreateDiscoveryFingerprint(document.RootElement, discovered);
            if (!_discoveryFingerprints.TryGetValue(discovered.SourceId, out var previous)
                || !CryptographicOperations.FixedTimeEquals(previous, fingerprint))
            {
                _knownDevices.TryGetValue(discovered.SourceId, out var priorDevice);
                await host_services.DeviceEvents.DeviceDiscoveredAsync(discovered, cancellationToken);
                _discoveryFingerprints[discovered.SourceId] = fingerprint;
                RemoveFriendlyAliases(discovered.SourceId);
                RegisterDiscoveredDevice(discovered);
                if (priorDevice is not null && !string.Equals(priorDevice.FriendlyName, discovered.FriendlyName, StringComparison.Ordinal)
                    && !_knownDevices.Values.Any(device => device.SourceId != discovered.SourceId
                        && string.Equals(device.FriendlyName, priorDevice.FriendlyName, StringComparison.Ordinal)))
                {
                    _friendlyNames.Remove(priorDevice.FriendlyName);
                }
            }

            _knownDevices[discovered.SourceId] = discovered;
            _missingSince.Remove(discovered.SourceId);
            var names = new HashSet<string>(_friendlyNames, StringComparer.Ordinal) { discovered.FriendlyName.Trim() };
            _friendlyNames = names;
            await UpdateSlashSubscriptionsAsync(names, cancellationToken);
        }
        finally
        {
            _ingestLock.Release();
        }
    }

    private JsonObject BuildZ2MDeviceElement(DiscoveredDeviceMessage message)
    {
        var raw = TryExtractRawZ2MDeviceNode(message);
        if (raw is not null)
        {
            if (raw.ContainsKey("ieee_address") || raw.ContainsKey("friendly_name"))
            {
                return raw;
            }

            var definition = raw.TryGetPropertyValue("definition", out var defNode) && defNode is JsonObject defObj
                ? (JsonObject)defObj.DeepClone()
                : raw;
            return WrapDefinition(message, definition);
        }

        SignalDegradedDiscoveryFidelity();
        return WrapDefinition(message, definition: null);
    }

    private void SignalDegradedDiscoveryFidelity()
    {
        if (_degradedDiscoveryFidelityWarned.TryAdd(instanceId, 0))
        {
            LogDiscoveryFidelityDegraded(logger, instanceId);
        }
    }

    private static JsonObject? TryExtractRawZ2MDeviceNode(DiscoveredDeviceMessage message)
    {
        if (message.Metadata is null || message.Metadata.Count == 0)
        {
            return null;
        }

        foreach (var key in RawZ2MDeviceMetadataKeys)
        {
            if (message.Metadata.TryGetValue(key, out var value) && value is not null
                && TryParseJsonObject(value) is { } node)
            {
                return node;
            }
        }

        return null;
    }

    private static JsonObject? TryParseJsonObject(object value)
    {
        try
        {
            var candidate = value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString() ?? string.Empty,
                JsonElement je => je.GetRawText(),
                JsonNode node => node.ToJsonString(),
                _ => null,
            };

            if (string.IsNullOrWhiteSpace(candidate))
            {
                return null;
            }

            return JsonNode.Parse(candidate) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject WrapDefinition(DiscoveredDeviceMessage message, JsonObject? definition)
    {
        var friendly = string.IsNullOrWhiteSpace(message.FriendlyName) ? message.ExternalId : message.FriendlyName!;

        var def = definition ?? new JsonObject();
        if (!def.ContainsKey("model") && !string.IsNullOrWhiteSpace(message.Model))
        {
            def["model"] = message.Model;
        }
        if (!def.ContainsKey("vendor") && !string.IsNullOrWhiteSpace(message.Vendor))
        {
            def["vendor"] = message.Vendor;
        }
        if (!def.ContainsKey("exposes"))
        {
            def["exposes"] = new JsonArray();
        }

        return new JsonObject
        {
            ["ieee_address"] = message.ExternalId,
            ["friendly_name"] = friendly,
            ["type"] = "EndDevice",
            ["definition"] = def,
        };
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Zigbee2Mqtt:{InstanceId}] Discovery fidelity degraded: a discovery frame carried no raw z2m bridge/devices element in Metadata, so the device was synthesized with empty exposes (DiscoveredUnknownDevice) instead of a full typed device. Suppressing further such signals for this instance.")]
    private static partial void LogDiscoveryFidelityDegraded(ILogger logger, Guid instanceId);
}
