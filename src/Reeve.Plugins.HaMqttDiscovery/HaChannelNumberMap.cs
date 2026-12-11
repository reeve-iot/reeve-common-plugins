using System.Text.Json;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed class HaChannelNumberMap
{
    private readonly Dictionary<string, Dictionary<string, int>> _numbers;
    private readonly Lock _sync = new();

    public HaChannelNumberMap() : this(new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase)) { }

    private HaChannelNumberMap(Dictionary<string, Dictionary<string, int>> numbers) => _numbers = numbers;

    public int GetOrAssign(string deviceId, string objectId)
    {
        lock (_sync)
        {
            if (!_numbers.TryGetValue(deviceId, out var device))
                _numbers[deviceId] = device = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (device.TryGetValue(objectId, out var number)) return number;
            number = device.Count == 0 ? 1 : device.Values.Max() + 1;
            device[objectId] = number;
            return number;
        }
    }

    public void AssignInitialSorted(string deviceId, IEnumerable<(string ObjectId, string Identity)> channels)
    {
        lock (_sync)
        {
            if (_numbers.TryGetValue(deviceId, out var existing) && existing.Count > 0) return;
            var device = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var channel in channels.DistinctBy(item => item.Identity, StringComparer.OrdinalIgnoreCase).OrderBy(item => item.ObjectId, StringComparer.OrdinalIgnoreCase))
                device[channel.Identity] = device.Count + 1;
            if (device.Count > 0) _numbers[deviceId] = device;
        }
    }

    public bool TryGet(string deviceId, string objectId, out int number)
    {
        lock (_sync)
        {
            number = 0;
            return _numbers.TryGetValue(deviceId, out var device) && device.TryGetValue(objectId, out number);
        }
    }

    public IReadOnlyCollection<string> MergeFrom(HaChannelNumberMap stored)
    {
        var storedData = stored.Snapshot();
        lock (_sync)
        {
            var renumbered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (deviceId, entries) in storedData)
            {
                if (!_numbers.TryGetValue(deviceId, out var local))
                    _numbers[deviceId] = local = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var used = new HashSet<int>(entries.Values);
                foreach (var (objectId, number) in entries)
                {
                    if (local.TryGetValue(objectId, out var prior) && prior != number)
                        renumbered.Add(deviceId);
                    local[objectId] = number;
                }
                foreach (var objectId in local.Keys.Where(key => !entries.ContainsKey(key)).ToList())
                {
                    var next = local[objectId];
                    if (used.Add(next)) continue;
                    next = Math.Max(local.Values.DefaultIfEmpty(0).Max(), used.DefaultIfEmpty(0).Max()) + 1;
                    local[objectId] = next;
                    used.Add(next);
                    renumbered.Add(deviceId);
                }
            }
            return renumbered;
        }
    }

    public bool HasNumber(string deviceId, string identity) => TryGet(deviceId, identity, out _);

    public HaChannelNumberMap SnapshotMap() => Deserialize(Serialize());

    private Dictionary<string, Dictionary<string, int>> Snapshot()
    {
        lock (_sync)
            return _numbers.ToDictionary(x => x.Key, x => new Dictionary<string, int>(x.Value, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyDictionary<string, int> ForDevice(string deviceId)
    {
        lock (_sync)
            return _numbers.TryGetValue(deviceId, out var device)
                ? new Dictionary<string, int>(device, StringComparer.OrdinalIgnoreCase)
                : Empty;
    }

    public string Serialize()
    {
        lock (_sync) return JsonSerializer.Serialize(_numbers, HaJson.Default.DictionaryStringDictionaryStringInt32);
    }

    public static HaChannelNumberMap Deserialize(string? json)
        => Deserialize(json, out _);

    public static HaChannelNumberMap Deserialize(string? json, out bool corrupt)
    {
        corrupt = false;
        if (string.IsNullOrWhiteSpace(json)) return new HaChannelNumberMap();
        try
        {
            var stored = JsonSerializer.Deserialize(json, HaJson.Default.DictionaryStringDictionaryStringInt32)
                ?? new Dictionary<string, Dictionary<string, int>>();
            return new HaChannelNumberMap(stored.ToDictionary(
                pair => pair.Key,
                pair => new Dictionary<string, int>(pair.Value, StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            corrupt = true;
            return new HaChannelNumberMap();
        }
    }

    private static readonly IReadOnlyDictionary<string, int> Empty = new Dictionary<string, int>();
}
