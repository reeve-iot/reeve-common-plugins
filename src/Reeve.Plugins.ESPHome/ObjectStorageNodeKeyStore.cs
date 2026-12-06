using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Plugins.ESPHome;

internal sealed partial class ObjectStorageNodeKeyStore
{
    private const string KeyPrefix = "api-key/";

    private readonly IObjectStorage? storage;
    private readonly ILogger logger;
    private readonly object cacheGate = new();
    private readonly Dictionary<string, CachedKey> cache = new(StringComparer.Ordinal);

    public ObjectStorageNodeKeyStore(IObjectStorage? storage, ILogger logger)
    {
        this.storage = storage;
        this.logger = logger;
    }

    public async Task<byte[]?> GetKeyAsync(string nodeId, CancellationToken ct)
    {
        var segment = Normalize(nodeId);
        if (storage is null)
        {
            return Cached(segment).Key;
        }

        var version = Cached(segment).Version;
        byte[]? key;
        try
        {
            key = await storage.GetBytesAsync(KeyPrefix + segment, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (Cached(segment).Key is { } known)
            {
                logger.LogWarning("[ESPHome] Reading the API encryption key of node {NodeId} failed ({Error}); using the key read before.", nodeId, ex.GetType().Name);
                return known;
            }

            throw new ApiKeyUnavailableException($"The API encryption key of node {nodeId} could not be read: {ex.GetType().Name}");
        }

        if (key is { Length: not NoiseHandshake.PskLength })
        {
            CacheIfCurrent(segment, version, null);
            throw new ApiKeyUnavailableException($"The stored API encryption key of node {nodeId} is not {NoiseHandshake.PskLength} bytes; set it again");
        }

        CacheIfCurrent(segment, version, key);
        return key;
    }

    public async Task SetKeyAsync(string nodeId, byte[] key, CancellationToken ct)
    {
        var segment = Normalize(nodeId);
        if (storage is not null)
        {
            await storage.PutBytesAsync(KeyPrefix + segment, key, new PutOptions(Sensitive: true), ct).ConfigureAwait(false);
        }
        Replace(segment, key);
    }

    public async Task RemoveKeyAsync(string nodeId, CancellationToken ct)
    {
        var segment = Normalize(nodeId);
        if (storage is not null)
        {
            await storage.DeleteAsync(KeyPrefix + segment, ct).ConfigureAwait(false);
        }
        Replace(segment, null);
    }

    public async Task<IReadOnlyList<string>> ListNodesAsync(CancellationToken ct)
    {
        if (storage is null)
        {
            lock (cacheGate)
            {
                return cache.Where(pair => pair.Value.Key is not null).Select(pair => pair.Key)
                    .OrderBy(k => k, StringComparer.Ordinal).ToArray();
            }
        }

        var nodes = new List<string>();
        await foreach (var key in storage.ListKeysAsync(KeyPrefix, ct).ConfigureAwait(false))
        {
            if (key.StartsWith(KeyPrefix, StringComparison.Ordinal))
            {
                nodes.Add(key[KeyPrefix.Length..]);
            }
        }
        return nodes.OrderBy(k => k, StringComparer.Ordinal).ToArray();
    }

    private CachedKey Cached(string segment)
    {
        lock (cacheGate)
        {
            return cache.GetValueOrDefault(segment);
        }
    }

    private void CacheIfCurrent(string segment, long version, byte[]? key)
    {
        lock (cacheGate)
        {
            if (cache.GetValueOrDefault(segment).Version == version)
            {
                cache[segment] = new CachedKey(version, key);
            }
        }
    }

    private void Replace(string segment, byte[]? key)
    {
        lock (cacheGate)
        {
            cache[segment] = new CachedKey(cache.GetValueOrDefault(segment).Version + 1, key);
        }
    }

    private readonly record struct CachedKey(long Version, byte[]? Key);

    internal static string Normalize(string nodeId) =>
        NoDotSegment(StorageSegmentRegex().Replace(nodeId.Trim().ToLowerInvariant(), "_"));

    // "." and ".." would address the parent prefix in a key-path store.
    private static string NoDotSegment(string segment) => segment is "." or ".." ? segment.Replace('.', '_') : segment;

    [GeneratedRegex("[^a-z0-9._-]", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex StorageSegmentRegex();
}

internal sealed class ApiKeyUnavailableException(string message) : Exception(message);
