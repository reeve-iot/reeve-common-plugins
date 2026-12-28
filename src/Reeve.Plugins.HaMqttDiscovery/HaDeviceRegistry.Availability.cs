using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace Reeve.Plugins.HaMqttDiscovery;

public sealed partial class HaDeviceRegistry
{
    private readonly ConcurrentDictionary<string, AvailabilityEntry> _availabilityTopicMap = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _availabilityPayloads = new(StringComparer.Ordinal);

    internal sealed record AvailabilitySubscriber(
        string DeviceSourceId, string ComponentId, HaAvailabilityTopic Source, HaValueTemplate? Template, HaAvailabilityMode Mode);

    internal sealed record AvailabilityEntry(ImmutableArray<AvailabilitySubscriber> Subscribers)
    {
        public IReadOnlyList<string> DeviceSourceIds =>
            Subscribers.Select(subscriber => subscriber.DeviceSourceId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal bool TryGetAvailabilityEntry(string topic, out AvailabilityEntry? entry) =>
        _availabilityTopicMap.TryGetValue(topic, out entry);

    internal bool FollowsAvailability(string deviceSourceId) =>
        _availabilityTopicMap.Values.Any(entry => entry.Subscribers.Any(subscriber =>
            string.Equals(subscriber.DeviceSourceId, deviceSourceId, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The devices whose availability a message on <paramref name="topic"/> decides. A component that combines its
    /// topics decides nothing while the topics it has not heard from could still change the outcome.
    /// </summary>
    internal IReadOnlyList<(string DeviceSourceId, bool Online)> ResolveAvailability(string topic, string payload)
    {
        if (!_availabilityTopicMap.TryGetValue(topic, out var entry))
            return [];
        if (entry.Subscribers.Any(subscriber => subscriber.Mode != HaAvailabilityMode.Latest))
            _availabilityPayloads[topic] = payload;

        return entry.Subscribers
            .Select(subscriber => (subscriber.DeviceSourceId, Online: subscriber.Mode == HaAvailabilityMode.Latest
                ? HaStateIngest.Availability(subscriber, payload)
                : CombinedAvailability(subscriber)))
            .Where(verdict => verdict.Online is not null)
            .GroupBy(verdict => verdict.DeviceSourceId, StringComparer.OrdinalIgnoreCase)
            .Select(device => (device.Key, device.Any(verdict => verdict.Online == true)))
            .ToList();
    }

    private bool? CombinedAvailability(AvailabilitySubscriber subscriber)
    {
        var decisive = subscriber.Mode == HaAvailabilityMode.Any;
        var undecided = false;
        foreach (var (topic, source) in AvailabilitySourcesOf(subscriber.ComponentId))
        {
            var online = _availabilityPayloads.TryGetValue(topic, out var payload) ? HaStateIngest.Availability(source, payload) : null;
            if (online == decisive)
                return decisive;
            undecided |= online is null;
        }

        return undecided ? null : !decisive;
    }

    private IEnumerable<(string Topic, AvailabilitySubscriber Source)> AvailabilitySourcesOf(string componentId)
    {
        if (!_componentTopics.TryGetValue(componentId, out var topics))
            yield break;
        foreach (var topic in topics)
        {
            if (!_availabilityTopicMap.TryGetValue(topic, out var entry))
                continue;
            foreach (var source in entry.Subscribers.Where(source => IsOf(source, componentId)))
                yield return (topic, source);
        }
    }

    private bool AddAvailabilitySubscriber(string topic, AvailabilitySubscriber subscriber)
    {
        var entry = _availabilityTopicMap.AddOrUpdate(
            topic,
            _ => new AvailabilityEntry([subscriber]),
            (_, existing) => new AvailabilityEntry(existing.Subscribers.Add(subscriber)));
        return entry.Subscribers.Length == 1;
    }

    private void RemoveAvailabilitySubscribers(string topic, string componentId)
    {
        while (_availabilityTopicMap.TryGetValue(topic, out var entry))
        {
            var kept = entry.Subscribers.RemoveAll(subscriber => IsOf(subscriber, componentId));
            if (kept.Length == entry.Subscribers.Length)
                return;
            if (kept.IsEmpty)
            {
                if (!_availabilityTopicMap.TryRemove(KeyValuePair.Create(topic, entry)))
                    continue;
                _availabilityPayloads.TryRemove(topic, out _);
                _droppedTopics.Enqueue(topic);
                return;
            }
            if (_availabilityTopicMap.TryUpdate(topic, new AvailabilityEntry(kept), entry))
                return;
        }
    }

    private static bool IsOf(AvailabilitySubscriber subscriber, string componentId) =>
        string.Equals(subscriber.ComponentId, componentId, StringComparison.OrdinalIgnoreCase);
}
