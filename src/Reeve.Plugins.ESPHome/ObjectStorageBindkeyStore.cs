using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Reeve.Ble.Decoding;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Plugins.ESPHome;

internal sealed partial class ObjectStorageBindkeyStore : IBindkeyStore
{
    private const string KeyPrefix = "bindkey/";

    private readonly IObjectStorage? storage;
    private readonly ILogger logger;
    private readonly ConcurrentDictionary<string, byte[]> cache = new(StringComparer.Ordinal);

    public ObjectStorageBindkeyStore(IObjectStorage? storage, ILogger logger)
    {
        this.storage = storage;
        this.logger = logger;
    }

    public byte[]? GetBindkey(string address) =>
        cache.TryGetValue(Normalize(address), out var key) ? key : null;

    public void SetBindkey(string address, byte[] bindkey) => cache[Normalize(address)] = bindkey;
    public void RemoveBindkey(string address) => cache.TryRemove(Normalize(address), out _);

    public async Task SetBindkeyAsync(string mac, byte[] key, CancellationToken ct)
    {
        var segment = Normalize(mac);
        if (storage is not null)
        {
            await storage.PutBytesAsync(KeyPrefix + segment, key, new PutOptions(Sensitive: true), ct).ConfigureAwait(false);
        }
        cache[segment] = key;
    }

    public async Task RemoveBindkeyAsync(string mac, CancellationToken ct)
    {
        var segment = Normalize(mac);
        if (storage is not null)
        {
            await storage.DeleteAsync(KeyPrefix + segment, ct).ConfigureAwait(false);
        }
        cache.TryRemove(segment, out _);
    }

    public async Task HydrateAsync(CancellationToken ct)
    {
        if (storage is null)
        {
            return;
        }

        try
        {
            await foreach (var key in storage.ListKeysAsync(KeyPrefix, ct).ConfigureAwait(false))
            {
                if (!key.StartsWith(KeyPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var bytes = await storage.GetBytesAsync(key, ct).ConfigureAwait(false);
                if (bytes is not null)
                {
                    cache[key[KeyPrefix.Length..]] = bytes;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[ESPHome] Failed to hydrate bindkey cache from object storage.");
        }
    }

    public IReadOnlyCollection<string> ListProvisionedAddresses() =>
        cache.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

    internal static string Normalize(string mac) =>
        NoDotSegment(StorageSegmentRegex().Replace(mac.ToUpperInvariant(), "_"));

    // "." and ".." would address the parent prefix in a key-path store.
    private static string NoDotSegment(string segment) => segment is "." or ".." ? segment.Replace('.', '_') : segment;

    [GeneratedRegex("[^A-Za-z0-9._-]", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex StorageSegmentRegex();
}
