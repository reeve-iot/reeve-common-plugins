using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Shared.Mqtt;
using static Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttJsonReader;
using static Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttKeys;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal sealed class Zigbee2MqttDeviceInventory(
    Guid instanceId,
    IPluginHostServices hostServices,
    ILogger logger,
    TimeProvider timeProvider,
    TimeSpan removalGracePeriod,
    Func<HashSet<string>, CancellationToken, Task> updateSlashSubscriptionsAsync,
    MqttDeviceAvailability availability)
{
    internal const int MaxDevicesPerSnapshot = 4096;

    internal const int MaxKnownDevices = MaxDevicesPerSnapshot;

    private readonly ConcurrentDictionary<string, TypedDiscoveredDevice> _deviceRegistry = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TypedDiscoveredDevice> _deviceAliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _discoveryFingerprints = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _missingSince = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypedDiscoveredDevice> _knownDevices = new(StringComparer.Ordinal);
    private ConcurrentDictionary<string, TypedDiscoveredDevice> _latestBridgeDevices = new(StringComparer.Ordinal);
    private int _hasBridgeDevicesSnapshot;
    private HashSet<string> _friendlyNames = new(StringComparer.Ordinal);
    private int _forceRediscovery;
    private bool _massDeletionWarningLogged;
    private bool _knownDeviceLimitLogged;

    private sealed record BridgeSnapshot(
        HashSet<string> Names,
        HashSet<string> PresentIds,
        List<(JsonElement Element, TypedDiscoveredDevice Device)> Devices);

    public HashSet<string> FriendlyNames => _friendlyNames;

    public bool HasBridgeDevicesSnapshot => Volatile.Read(ref _hasBridgeDevicesSnapshot) != 0;

    public void RequestRediscovery() => Interlocked.Exchange(ref _forceRediscovery, 1);

    public bool TryGetLatestBridgeDevice(string sourceId, out TypedDiscoveredDevice device) =>
        Volatile.Read(ref _latestBridgeDevices).TryGetValue(sourceId, out device!);

    public bool TryGetRegisteredDevice(string sourceId, out TypedDiscoveredDevice device) =>
        _deviceRegistry.TryGetValue(sourceId, out device!);

    public bool TryGetDiscoveredDevice(string key, out TypedDiscoveredDevice discovered) =>
        _deviceRegistry.TryGetValue(key, out discovered!) || _deviceAliases.TryGetValue(key, out discovered!);

    public string ResolveDeviceSourceId(string friendlyName)
    {
        if (TryGetDiscoveredDevice(friendlyName, out var discovered))
            return discovered.SourceId;

        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("[Zigbee2Mqtt:{InstanceId}] Device {FriendlyName} has no discovery record; reporting with its friendly name.", instanceId, friendlyName);
        return friendlyName;
    }

    public IReadOnlyCollection<string> GetKnownDeviceIds() => [.. _knownDevices.Keys];

    public void Forget()
    {
        _deviceRegistry.Clear();
        _deviceAliases.Clear();
        _discoveryFingerprints.Clear();
        _missingSince.Clear();
        _knownDevices.Clear();
        Volatile.Write(ref _latestBridgeDevices, new ConcurrentDictionary<string, TypedDiscoveredDevice>(StringComparer.Ordinal));
        Volatile.Write(ref _hasBridgeDevicesSnapshot, 0);
        _friendlyNames = new HashSet<string>(StringComparer.Ordinal);
        _massDeletionWarningLogged = false;
        _knownDeviceLimitLogged = false;
    }

    public async Task ProcessBridgeDevicesAsync(string payload, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(payload);
        if (!TryReadSnapshotDevices(document.RootElement, out var devicesElement))
        {
            return;
        }

        Volatile.Write(ref _hasBridgeDevicesSnapshot, 1);

        if (Interlocked.Exchange(ref _forceRediscovery, 0) != 0) _discoveryFingerprints.Clear();

        var snapshot = ReadSnapshot(devicesElement);

        var now = timeProvider.GetUtcNow();
        _friendlyNames = snapshot.Names;
        await updateSlashSubscriptionsAsync(snapshot.Names, cancellationToken);

        var rejectRemoval = ApplyRemovalGuard(devicesElement, snapshot);

        foreach (var (element, discovered) in snapshot.Devices)
        {
            if (!IsOverDeviceLimit(discovered.SourceId))
                await DiscoverIfChangedAsync(element, discovered, cancellationToken);
        }

        if (rejectRemoval) return;

        await RemoveOrMarkMissingAsync(snapshot.PresentIds, now, cancellationToken);
    }

    public void ProcessBridgeEvent(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeElement)) return;
        var type = typeElement.ValueKind == JsonValueKind.String ? typeElement.GetString() : null;
        if (type is not ("device_leave" or "device_joined" or "device_announce")) return;
        var data = root.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
        var known = FindKnownDevice(TryReadString(data, "ieee_address"), TryReadString(data, FriendlyNameKey));
        if (known is null) return;

        if (type == "device_leave")
        {
            if (!_missingSince.ContainsKey(known.SourceId)) _missingSince[known.SourceId] = timeProvider.GetUtcNow();
        }
        else
        {
            _missingSince.Remove(known.SourceId);
        }
    }

    public async Task ProcessDeviceRemoveResponseAsync(string payload, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || TryReadString(root, "status") != "ok" ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return;
        var id = TryReadString(data, "ieee_address") ?? TryReadString(data, "id");
        var name = TryReadString(data, FriendlyNameKey);
        var device = id is not null && _knownDevices.TryGetValue(id, out var byId) ? byId
            : _knownDevices.Values.FirstOrDefault(d => (id is not null && (d.FriendlyName == id || d.SourceTopic == id)) ||
                (name is not null && (d.FriendlyName == name || d.SourceTopic == name)));
        if (device is not null) await TryRemoveDeviceAsync(device, cancellationToken);
    }

    public async Task RemoveDevicesMissingPastGraceAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var (id, since) in _missingSince.ToArray())
        {
            if (now - since >= removalGracePeriod && _knownDevices.TryGetValue(id, out var known))
                await TryRemoveDeviceAsync(known, cancellationToken);
        }
    }

    public async Task IngestDiscoveredDeviceAsync(JsonElement element, string externalId, CancellationToken cancellationToken)
    {
        var discovered = Zigbee2MqttDeviceClassifier.Parse(element);
        if (discovered is null)
        {
            var sourceId = TryReadString(element, "ieee_address") ?? externalId;
            if (sourceId is not null) Volatile.Read(ref _latestBridgeDevices).TryRemove(sourceId, out _);
            return;
        }

        Volatile.Read(ref _latestBridgeDevices)[discovered.SourceId] = discovered;

        var fingerprint = CreateDiscoveryFingerprint(element, discovered);
        if (!_discoveryFingerprints.TryGetValue(discovered.SourceId, out var previous)
            || !CryptographicOperations.FixedTimeEquals(previous, fingerprint))
        {
            _knownDevices.TryGetValue(discovered.SourceId, out var priorDevice);
            await PublishAsync(discovered, cancellationToken);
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
        await updateSlashSubscriptionsAsync(names, cancellationToken);
    }

    private bool TryReadSnapshotDevices(JsonElement root, out JsonElement devicesElement)
    {
        devicesElement = root.ValueKind switch
        {
            JsonValueKind.Array => root,
            JsonValueKind.Object when root.TryGetProperty("devices", out var nested) && nested.ValueKind == JsonValueKind.Array => nested,
            _ => default
        };

        if (devicesElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        if (devicesElement.GetArrayLength() > MaxDevicesPerSnapshot)
        {
            logger.LogWarning("[{InstanceId}] Ignoring bridge/devices snapshot that lists {Count} devices, over the limit of {Limit}.",
                instanceId, devicesElement.GetArrayLength(), MaxDevicesPerSnapshot);
            return false;
        }

        return true;
    }

    private BridgeSnapshot ReadSnapshot(JsonElement devicesElement)
    {
        var snapshot = new BridgeSnapshot(new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), []);
        foreach (var element in devicesElement.EnumerateArray())
        {
            var routeName = TryReadString(element, FriendlyNameKey);
            if (routeName is not null)
            {
                snapshot.Names.Add(routeName.Trim());
            }

            var discovered = TryParseTypedDiscoveredDevice(element);
            if (discovered is not null)
            {
                snapshot.Devices.Add((element, discovered));
                snapshot.PresentIds.Add(discovered.SourceId);
                _missingSince.Remove(discovered.SourceId);
            }
        }

        return snapshot;
    }

    private bool ApplyRemovalGuard(JsonElement devicesElement, BridgeSnapshot snapshot)
    {
        var knownNonCoordinators = _knownDevices.Where(pair => pair.Value is not DiscoveredCoordinatorDevice).ToArray();
        var missingNonCoordinators = knownNonCoordinators.Count(pair => !snapshot.PresentIds.Contains(pair.Key));
        var coordinatorOnly = devicesElement.GetArrayLength() == 1 &&
            TryParseTypedDiscoveredDevice(devicesElement[0]) is DiscoveredCoordinatorDevice && missingNonCoordinators >= 2;
        var massRemoval = knownNonCoordinators.Length >= 3 && missingNonCoordinators > knownNonCoordinators.Length / 2;
        var rejectRemoval = missingNonCoordinators > 0 && (coordinatorOnly || massRemoval);
        if (rejectRemoval)
        {
            if (!_massDeletionWarningLogged)
            {
                _massDeletionWarningLogged = true;
                logger.LogWarning("[{InstanceId}] Ignoring bridge/devices snapshot that would remove {MissingCount} of {KnownCount} known devices.", instanceId, missingNonCoordinators, knownNonCoordinators.Length);
            }
            MergeLatestBridgeDevices(snapshot.Devices);
        }
        else
        {
            _massDeletionWarningLogged = false;
            var latest = new ConcurrentDictionary<string, TypedDiscoveredDevice>(
                snapshot.Devices.Select(item => new KeyValuePair<string, TypedDiscoveredDevice>(item.Device.SourceId, item.Device)),
                StringComparer.Ordinal);
            Volatile.Write(ref _latestBridgeDevices, latest);
        }

        return rejectRemoval;
    }

    private void MergeLatestBridgeDevices(List<(JsonElement Element, TypedDiscoveredDevice Device)> devices)
    {
        var merged = new ConcurrentDictionary<string, TypedDiscoveredDevice>(
            Volatile.Read(ref _latestBridgeDevices), StringComparer.Ordinal);
        foreach (var (_, discovered) in devices)
        {
            if (merged.ContainsKey(discovered.SourceId) || merged.Count < MaxKnownDevices)
                merged[discovered.SourceId] = discovered;
        }
        Volatile.Write(ref _latestBridgeDevices, merged);
    }

    private bool IsOverDeviceLimit(string sourceId)
    {
        if (_knownDevices.ContainsKey(sourceId) || _knownDevices.Count < MaxKnownDevices)
        {
            return false;
        }

        if (!_knownDeviceLimitLogged)
        {
            _knownDeviceLimitLogged = true;
            logger.LogWarning("[{InstanceId}] Not adding Zigbee2MQTT device {SourceId}: an instance tracks at most {Limit} devices.",
                instanceId, sourceId, MaxKnownDevices);
        }

        return true;
    }

    private async Task DiscoverIfChangedAsync(JsonElement element, TypedDiscoveredDevice discovered, CancellationToken cancellationToken)
    {
        var fingerprint = CreateDiscoveryFingerprint(element, discovered);
        if (_discoveryFingerprints.TryGetValue(discovered.SourceId, out var previous) && CryptographicOperations.FixedTimeEquals(previous, fingerprint))
        {
            _knownDevices[discovered.SourceId] = discovered;
            return;
        }
        try
        {
            await PublishAsync(discovered, cancellationToken);
            _discoveryFingerprints[discovered.SourceId] = fingerprint;
            RemoveFriendlyAliases(discovered.SourceId);
            RegisterDiscoveredDevice(discovered);
            _knownDevices[discovered.SourceId] = discovered;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[{InstanceId}] Could not discover Zigbee2MQTT device {SourceId}; it will be retried.", instanceId, discovered.SourceId);
        }
    }

    private async Task PublishAsync(TypedDiscoveredDevice discovered, CancellationToken cancellationToken)
    {
        await hostServices.DeviceEvents.DeviceDiscoveredAsync(discovered, cancellationToken);
        availability.MoveReport(discovered.FriendlyName, discovered.SourceId);
        await availability.KeepOfflineAsync(discovered.SourceId, isLiveMessage: false, cancellationToken);
    }

    private async Task RemoveOrMarkMissingAsync(HashSet<string> presentIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var (id, known) in _knownDevices.ToArray())
        {
            if (presentIds.Contains(id)) continue;
            if (!_missingSince.TryGetValue(id, out var since)) _missingSince[id] = since = now;
            if (now - since >= removalGracePeriod) await TryRemoveDeviceAsync(known, cancellationToken);
        }
    }

    private TypedDiscoveredDevice? FindKnownDevice(string? id, string? friendlyName) =>
        id is not null && _knownDevices.TryGetValue(id, out var byId) ? byId
            : friendlyName is not null ? _knownDevices.Values.FirstOrDefault(d => d.FriendlyName == friendlyName) : null;

    private async Task TryRemoveDeviceAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken)
    {
        Volatile.Read(ref _latestBridgeDevices).TryRemove(device.SourceId, out _);
        try
        {
            await hostServices.DeviceEvents.DeviceRemovedAsync(device.SourceId, cancellationToken);
            _knownDevices.Remove(device.SourceId);
            availability.Forget(device.SourceId);
            _missingSince.Remove(device.SourceId);
            _discoveryFingerprints.Remove(device.SourceId);
            RemoveFriendlyAliases(device.SourceId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _missingSince.TryAdd(device.SourceId, timeProvider.GetUtcNow());
            logger.LogWarning(ex, "[{InstanceId}] Could not remove Zigbee2MQTT device {SourceId}; it will be retried.", instanceId, device.SourceId);
        }
    }

    private static byte[] CreateDiscoveryFingerprint(JsonElement element, TypedDiscoveredDevice device)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(device.SourceId);
        Append(device.FriendlyName);
        Append(TryReadString(element, "type") ?? string.Empty);
        if (element.TryGetProperty("definition", out var definition))
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(definition.GetRawText()));
        hash.AppendData([0]);
        Append(TryReadString(element, "software_build_id") ?? string.Empty);
        Append(TryReadString(element, "network_address") ?? string.Empty);
        return hash.GetHashAndReset();

        void Append(string value)
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(value));
            hash.AppendData([0]);
        }
    }

    private void RemoveFriendlyAliases(string sourceId)
    {
        _deviceRegistry.TryRemove(sourceId, out _);
        foreach (var key in _deviceAliases.Where(pair => pair.Value.SourceId == sourceId).Select(pair => pair.Key).ToArray())
            _deviceAliases.TryRemove(key, out _);
    }

    private void RegisterDiscoveredDevice(TypedDiscoveredDevice discovered)
    {
        _deviceRegistry[discovered.SourceId] = discovered;
        foreach (var key in new[] { discovered.SourceTopic, discovered.FriendlyName })
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                _deviceAliases[key] = discovered;
            }
        }
    }

    private TypedDiscoveredDevice? TryParseTypedDiscoveredDevice(JsonElement element)
    {
        try
        {
            return Zigbee2MqttDeviceClassifier.Parse(element);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or JsonException)
        {
            logger.LogWarning("[{InstanceId}] Skipping a bridge/devices entry that could not be read: {Reason}", instanceId, ex.Message);
            return null;
        }
    }
}
