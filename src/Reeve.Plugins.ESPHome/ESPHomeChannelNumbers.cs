using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Plugins.ESPHome;

internal sealed class EspHomeChannelNumbers
{
    private const string KeyPrefix = "channels/";

    private readonly IObjectStorage? storage;
    private readonly ILogger logger;
    private readonly ConcurrentDictionary<string, Dictionary<string, int>> nodes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1, 1);

    public EspHomeChannelNumbers(IObjectStorage? storage, ILogger logger)
    {
        this.storage = storage;
        this.logger = logger;
    }

    public async Task<IReadOnlyDictionary<string, int>> ResolveAsync(string node, IEnumerable<string> objectIds, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var map = nodes.GetOrAdd(node, static _ => new Dictionary<string, int>(StringComparer.Ordinal));
            var changed = await MergeStoredAsync(node, map, ct).ConfigureAwait(false);

            var next = map.Count == 0 ? 0 : map.Values.Max() + 1;
            foreach (var objectId in objectIds.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal))
            {
                if (map.ContainsKey(objectId)) continue;
                map[objectId] = next++;
                changed = true;
            }

            if (changed) await PersistAsync(node, map, ct).ConfigureAwait(false);
            return new Dictionary<string, int>(map, StringComparer.Ordinal);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> MergeStoredAsync(string node, Dictionary<string, int> map, CancellationToken ct)
    {
        if (storage is null) return false;
        try
        {
            var bytes = await storage.GetBytesAsync(StorageKey(node), ct).ConfigureAwait(false);
            if (bytes is null) return map.Count > 0;

            var stored = JsonSerializer.Deserialize(bytes, ESPHomeJson.Default.DictionaryStringInt32) ?? [];
            var changed = false;
            foreach (var (objectId, number) in stored)
            {
                if (map.TryGetValue(objectId, out var local) && local == number) continue;
                map[objectId] = number;
                changed = true;
            }

            var used = new HashSet<int>(stored.Values);
            var next = -1;
            foreach (var objectId in map.Keys.Where(id => !stored.ContainsKey(id)).OrderBy(id => id, StringComparer.Ordinal).ToList())
            {
                changed = true;
                if (used.Add(map[objectId])) continue;
                if (next < 0) next = Math.Max(map.Values.Max(), used.Max()) + 1;
                map[objectId] = next;
                used.Add(next++);
            }
            return changed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[ESPHome] Could not read the channel numbers of {Node}; keeping the in-memory map.", node);
            return false;
        }
    }

    private async Task PersistAsync(string node, Dictionary<string, int> map, CancellationToken ct)
    {
        if (storage is null) return;
        try
        {
            await storage.PutBytesAsync(StorageKey(node), JsonSerializer.SerializeToUtf8Bytes(map, ESPHomeJson.Default.DictionaryStringInt32), null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[ESPHome] Could not persist the channel numbers of {Node}; they are kept in memory and retried.", node);
        }
    }

    private static string StorageKey(string node) => KeyPrefix + ObjectStorageBindkeyStore.Normalize(node);
}
