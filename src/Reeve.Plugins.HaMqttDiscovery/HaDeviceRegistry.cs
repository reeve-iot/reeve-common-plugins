using System.Collections.Concurrent;
using System.Collections.Immutable;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.HaMqttDiscovery;

public sealed partial class HaDeviceRegistry
{
    private const string StateValueKey = "state";
    private const string CommandTemplateKey = "command_template";

    /// <summary>The most components one device may have; further new components of it are ignored.</summary>
    public const int MaxComponentsPerDevice = 512;

    /// <summary>The most components one instance tracks across all devices; further new components are ignored.</summary>
    public const int MaxComponents = 8192;

    private readonly HaChannelNumberMap _channelNumbers;
    /// <summary>The most state and availability topics one instance subscribes to; further new topics are refused.</summary>
    public const int MaxTopics = 16384;

    private readonly string? _discoveryTopicPrefix;
    private readonly ConcurrentQueue<string> _droppedTopics = new();
    private int _componentCount;
    private readonly ConcurrentDictionary<string, DeviceComponents> _deviceComponents = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ImmutableArray<StateSubscriptionEntry>> _stateTopicMap = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Dictionary<string, HaCommandRoute>> _commandRoutes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ImmutableHashSet<string>> _componentTopics = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The command routes each component registered, by component key, so a component that is re-published without
    /// one of its command topics, or removed, takes that route with it instead of leaving it behind.
    /// </summary>
    private readonly ConcurrentDictionary<string, Dictionary<string, HaCommandRoute>> _componentRoutes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _readingStateKeys = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, TypedDiscoveredDevice> _discoveredDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _removalsOwed = new(StringComparer.OrdinalIgnoreCase);

    internal HaDeviceRegistry(HaChannelNumberMap? channelNumbers = null, string? discoveryPrefix = null)
    {
        _channelNumbers = channelNumbers ?? new HaChannelNumberMap();
        _discoveryTopicPrefix = string.IsNullOrEmpty(discoveryPrefix) ? null : discoveryPrefix + "/";
    }

    /// <summary>
    /// Whether a state or availability topic from a discovery config may be subscribed to. Wildcards would subscribe
    /// the plugin to traffic of other devices, a leading '$' reaches broker-internal and shared-subscription topics,
    /// and a config topic under the discovery prefix would make another device's discovery config read as state.
    /// State topics under the discovery prefix that are not config topics stay allowed: devices commonly set "~" to
    /// their discovery node.
    /// </summary>
    internal static bool IsSubscribableTopic(string topic, string? discoveryTopicPrefix) =>
        topic.IndexOfAny(['+', '#', '\0']) < 0
        && !topic.StartsWith('$')
        && !(discoveryTopicPrefix is not null
             && topic.StartsWith(discoveryTopicPrefix, StringComparison.OrdinalIgnoreCase)
             && topic.EndsWith("/config", StringComparison.OrdinalIgnoreCase));

    internal sealed record StateSubscriptionEntry(
        string DeviceSourceId,
        string? StateKey,
        HaStateRead Read,
        string ComponentId,
        HaValueTemplate? Template = null,
        HaColorFormat ColorFormat = HaColorFormat.None,
        bool ColorTempKelvin = false,
        HaBinaryPayloads? Binary = null,
        HaPercentScale? Scale = null,
        ValueMap<string>? Tokens = null);

    internal sealed record HaBinaryPayloads(string On, string Off);

    public sealed record RegistrationResult(
        string DeviceSourceId,
        TypedDiscoveredDevice DiscoveredDevice,
        IReadOnlyList<string> NewTopics,
        IReadOnlyList<string> RefusedTemplates,
        IReadOnlyList<string>? RefusedTopics = null);

    public sealed record RemovalResult(
        bool WasRemoved,
        string? RemovedDeviceSourceId,
        TypedDiscoveredDevice? UpdatedDevice,
        IReadOnlyList<string>? NewTopics = null);

    private static readonly RemovalResult NothingRemoved = new(false, null, null);

    public RegistrationResult? AddOrUpdate(HaComponentConfig component)
    {
        var deviceSourceId = component.DeviceSourceId!;
        var friendlyName = component.DeviceName ?? component.Name ?? deviceSourceId;

        while (true)
        {
            if (!_deviceComponents.TryGetValue(deviceSourceId, out var components))
            {
                if (Volatile.Read(ref _componentCount) >= MaxComponents)
                    return null;
                components = _deviceComponents.GetOrAdd(deviceSourceId, _ => new DeviceComponents());
            }

            lock (components)
            {
                // A concurrent removal may have taken this list out of the registry; adding to it would lose the
                // component and leave the count one too high, so start over with the current list.
                if (!_deviceComponents.TryGetValue(deviceSourceId, out var current) || !ReferenceEquals(current, components))
                    continue;
                return AddOrUpdateLocked(component, deviceSourceId, friendlyName, components);
            }
        }
    }

    private RegistrationResult? AddOrUpdateLocked(
        HaComponentConfig component, string deviceSourceId, string friendlyName, DeviceComponents components)
    {
        if (!components.Holds(component) && (components.Count >= MaxComponentsPerDevice || Volatile.Read(ref _componentCount) >= MaxComponents))
        {
            if (components.Count == 0)
                _deviceComponents.TryRemove(KeyValuePair.Create(deviceSourceId, components));
            return null;
        }

        var countBefore = components.Count;
        var change = components.Place(component);
        Interlocked.Add(ref _componentCount, components.Count - countBefore);
        if (change.IsEmpty)
            return new RegistrationResult(deviceSourceId, _discoveredDevices.GetValueOrDefault(deviceSourceId) ?? Describe(deviceSourceId, friendlyName, components), [], []);

        var refusedTemplates = new List<string>();
        var refusedTopics = new List<string>();
        var newTopics = Apply(change, deviceSourceId, components, refusedTemplates, refusedTopics);
        return new RegistrationResult(deviceSourceId, Describe(deviceSourceId, friendlyName, components), newTopics, refusedTemplates, refusedTopics);
    }

    private List<string> Apply(
        ComponentChange change, string deviceSourceId, DeviceComponents components, List<string> refusedTemplates, List<string>? refusedTopics)
    {
        var rebuilt = change.Added.Select(component => ComponentKey(deviceSourceId, component)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in change.Dropped.Select(component => ComponentKey(deviceSourceId, component)).Where(key => !rebuilt.Contains(key)))
            RemoveComponentTopics(deviceSourceId, key);
        return BuildRoutes(change.Added, deviceSourceId, components, refusedTemplates, refusedTopics);
    }

    private List<string> BuildRoutes(
        IReadOnlyList<HaComponentConfig> added, string deviceSourceId, DeviceComponents components, List<string> refusedTemplates, List<string>? refusedTopics)
    {
        foreach (var component in added)
        {
            if (string.Equals(component.ComponentType, "switch", StringComparison.OrdinalIgnoreCase))
                _channelNumbers.GetOrAssign(deviceSourceId, ChannelIdentity(component));
        }

        var readingKeys = HaDeviceMapper.ReadingStateKeys(components.InForce);
        var newTopics = new List<string>();
        foreach (var component in added)
            newTopics.AddRange(BuildRoutesForComponent(component, deviceSourceId, refusedTemplates, readingKeys, refusedTopics));
        newTopics.AddRange(RekeyReadings(deviceSourceId, readingKeys));
        return newTopics;
    }

    private TypedDiscoveredDevice Describe(string deviceSourceId, string friendlyName, DeviceComponents components) =>
        _discoveredDevices[deviceSourceId] = HaDeviceMapper.Map(
            deviceSourceId, friendlyName, deviceSourceId, components.InForce.AsReadOnly(), _channelNumbers.ForDevice(deviceSourceId));

    public void Remove(string deviceSourceId)
    {
        _commandRoutes.TryRemove(deviceSourceId, out _);
        _discoveredDevices.TryRemove(deviceSourceId, out _);

        if (_deviceComponents.TryRemove(deviceSourceId, out var components))
        {
            lock (components)
            {
                Interlocked.Add(ref _componentCount, -components.Count);
                foreach (var c in components.InForce)
                    RemoveComponentTopics(deviceSourceId, ComponentKey(deviceSourceId, c));
                components.Clear();
            }
        }
    }

    private void RemoveComponentTopics(string deviceSourceId, string compKey)
    {
        RemoveComponentRoutes(deviceSourceId, compKey);
        _readingStateKeys.TryRemove(compKey, out _);
        if (_componentTopics.TryRemove(compKey, out var topics))
        {
            foreach (var topic in topics)
            {
                RemoveStateEntries(topic, compKey);
                RemoveAvailabilitySubscribers(topic, compKey);
            }
        }
    }

    /// <summary>
    /// Removes the routes the component registered, unless another component has since replaced one. When another
    /// component of the device registered the same command key earlier, its route takes the place again.
    /// </summary>
    private void RemoveComponentRoutes(string deviceSourceId, string compKey)
    {
        if (!_componentRoutes.TryRemove(compKey, out var owned) || !_commandRoutes.TryGetValue(deviceSourceId, out var routes))
            return;
        var devicePrefix = deviceSourceId + "|";
        lock (routes)
        {
            foreach (var (commandKey, route) in owned)
            {
                if (!routes.TryGetValue(commandKey, out var current) || !ReferenceEquals(current, route))
                    continue;
                routes.Remove(commandKey);
                foreach (var (otherKey, otherRoutes) in _componentRoutes)
                {
                    if (otherKey.StartsWith(devicePrefix, StringComparison.OrdinalIgnoreCase)
                        && otherRoutes.TryGetValue(commandKey, out var other))
                    {
                        routes[commandKey] = other;
                        break;
                    }
                }
            }
        }
    }

    private void RemoveStateEntries(string topic, string compKey)
    {
        while (_stateTopicMap.TryGetValue(topic, out var entries))
        {
            var kept = entries.RemoveAll(e => string.Equals(e.ComponentId, compKey, StringComparison.OrdinalIgnoreCase));
            if (kept.Length == entries.Length)
                return;
            if (kept.IsEmpty)
            {
                if (_stateTopicMap.TryRemove(KeyValuePair.Create(topic, entries)))
                {
                    _droppedTopics.Enqueue(topic);
                    return;
                }
            }
            else if (_stateTopicMap.TryUpdate(topic, kept, entries))
                return;
        }
    }

    /// <summary>
    /// Returns the topics no component reads any more since the last call, so the plugin can unsubscribe from them.
    /// A topic that was dropped and registered again in the meantime is not returned.
    /// </summary>
    internal List<string> DrainDroppedTopics()
    {
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        while (_droppedTopics.TryDequeue(out var topic))
            dropped.Add(topic);
        return dropped.Where(topic => !_stateTopicMap.ContainsKey(topic) && !_availabilityTopicMap.ContainsKey(topic)).ToList();
    }

    public RemovalResult RemoveComponent(string componentType, string nodeId, string objectId, string? discoveryTopic = null) =>
        TakeFromTopic(componentType, nodeId, objectId, discoveryTopic, isGivenUp: false);

    internal RemovalResult GiveUpTopic(string componentType, string nodeId, string objectId, string discoveryTopic) =>
        TakeFromTopic(componentType, nodeId, objectId, discoveryTopic, isGivenUp: true);

    private RemovalResult TakeFromTopic(string componentType, string nodeId, string objectId, string? discoveryTopic, bool isGivenUp)
    {
        var described = new HaComponentConfig { ComponentType = componentType, NodeId = nodeId, ObjectId = objectId };
        if (discoveryTopic is not null) described.DiscoveryTopic = discoveryTopic;
        foreach (var (deviceId, components) in _deviceComponents)
        {
            lock (components)
            {
                if (components.Find(described) is not { } held) continue;
                var countBefore = components.Count;
                var change = isGivenUp ? components.GiveUpTopic(held) : components.Remove(held);
                Interlocked.Add(ref _componentCount, components.Count - countBefore);
                return change.IsEmpty ? NothingRemoved : CompleteRemoval(deviceId, components, change);
            }
        }

        return NothingRemoved;
    }

    private RemovalResult CompleteRemoval(string deviceId, DeviceComponents components, ComponentChange change)
    {
        var newTopics = Apply(change, deviceId, components, [], null);
        if (components.Count == 0)
        {
            Remove(deviceId);
            return new RemovalResult(true, deviceId, null);
        }

        var friendlyName = components.InForce.FirstOrDefault(c => c.DeviceName != null)?.DeviceName
            ?? components.InForce.FirstOrDefault(c => c.Name != null)?.Name
            ?? deviceId;
        return new RemovalResult(true, null, Describe(deviceId, friendlyName, components), newTopics);
    }

    internal bool TryGetStateEntries(string topic, out IReadOnlyList<StateSubscriptionEntry> entries)
    {
        var found = _stateTopicMap.TryGetValue(topic, out var stored) && !stored.IsEmpty;
        entries = found ? stored : [];
        return found;
    }

    public bool TryGetCommandRoutes(string deviceSourceId, out Dictionary<string, HaCommandRoute>? routes) =>
        _commandRoutes.TryGetValue(deviceSourceId, out routes);

    public bool TryGetDiscoveredDevice(string deviceSourceId, out TypedDiscoveredDevice? discovered) =>
        _discoveredDevices.TryGetValue(deviceSourceId, out discovered);

    internal IReadOnlyCollection<string> GetDiscoveredDeviceIds() => [.. _discoveredDevices.Keys];

    internal HaHandOvers HandOvers { get; } = new();

    public void OweRemovalOnceGone(string deviceSourceId) => _removalsOwed.TryAdd(deviceSourceId, 0);

    public bool OwesRemoval(string deviceSourceId) => _removalsOwed.ContainsKey(deviceSourceId);

    public void SettleRemoval(string deviceSourceId) => _removalsOwed.TryRemove(deviceSourceId, out _);

    public int TopicsSubscribed => _stateTopicMap.Count + _availabilityTopicMap.Count;

    public int ConfigsParsed => _deviceComponents.Values.Sum(list =>
    {
        lock (list) { return list.Count; }
    });

    private List<string> RekeyReadings(
        string deviceSourceId, IReadOnlyDictionary<HaComponentConfig, string> readingKeys)
    {
        var newTopics = new List<string>();
        foreach (var (reading, key) in readingKeys)
        {
            if (_readingStateKeys.TryGetValue(ComponentKey(deviceSourceId, reading), out var registered)
                && string.Equals(registered, key, StringComparison.Ordinal))
                continue;
            newTopics.AddRange(BuildRoutesForComponent(reading, deviceSourceId, [], readingKeys));
        }
        return newTopics;
    }

    private List<string> BuildRoutesForComponent(
        HaComponentConfig c, string deviceSourceId, List<string> refusedTemplates, IReadOnlyDictionary<HaComponentConfig, string> readingKeys,
        List<string>? refusedTopics = null)
    {
        var newTopics = new List<string>();
        var compKey = ComponentKey(deviceSourceId, c);
        if (_componentTopics.TryGetValue(compKey, out var previousTopics))
        {
            foreach (var topic in previousTopics)
            {
                RemoveStateEntries(topic, compKey);
                RemoveAvailabilitySubscribers(topic, compKey);
            }
        }

        RemoveComponentRoutes(deviceSourceId, compKey);
        refusedTemplates.AddRange(c.RefusedCommandTemplates);

        new ComponentRouteBuilder(this, c, deviceSourceId, compKey, refusedTemplates, readingKeys, refusedTopics, newTopics).Build();

        return newTopics;
    }

    private static string? ColorCommandTemplateKey(HaColorFormat format) => format switch
    {
        HaColorFormat.HueSaturation => "hs_command_template",
        HaColorFormat.Xy => "xy_command_template",
        HaColorFormat.Rgb => "rgb_command_template",
        _ => null,
    };

    private static string? ColorTemplateKey(HaColorFormat format) => format switch
    {
        HaColorFormat.HueSaturation => "hs_value_template",
        HaColorFormat.Xy => "xy_value_template",
        HaColorFormat.Rgb => "rgb_value_template",
        _ => null,
    };

    private static string ComponentKey(string deviceSourceId, HaComponentConfig component) =>
        $"{deviceSourceId}|{TopicKey(component)}";

    internal static string ChannelIdentity(HaComponentConfig component) =>
        string.IsNullOrWhiteSpace(component.UniqueId) ? component.ObjectId : component.UniqueId;
}

internal enum HaStateRead
{
    Value,
    MergeJson,
    JsonLight,
    Color,
    Percent,
    Valve,
}
