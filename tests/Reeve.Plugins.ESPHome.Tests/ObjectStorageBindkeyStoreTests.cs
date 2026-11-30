using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ObjectStorageBindkeyStoreTests
{
    private const string Mac = "A4:C1:38:00:00:01";
    private static readonly byte[] Key = Convert.FromHexString("00112233445566778899aabbccddeeff");

    [Fact]
    public async Task SetBindkeyAsync_MakesKeyReadableImmediately_ThroughColonMac_NoRestart()
    {
        var storage = new FakeObjectStorage();
        var store = new ObjectStorageBindkeyStore(storage, NullLogger.Instance);

        await store.SetBindkeyAsync(Mac, Key, default);

        store.GetBindkey(Mac).Should().Equal(Key);
        storage.Written.Should().ContainKey("bindkey/A4_C1_38_00_00_01");
        storage.LastPutSensitive.Should().BeTrue();
    }

    [Fact]
    public async Task Normalize_UpperCasesAndReplacesColons_MatchingBtScheme()
    {
        ObjectStorageBindkeyStore.Normalize("a4:c1:38:00:00:01").Should().Be("A4_C1_38_00_00_01");

        var store = new ObjectStorageBindkeyStore(new FakeObjectStorage(), NullLogger.Instance);
        await store.SetBindkeyAsync("a4:c1:38:00:00:01", Key, default);
        store.GetBindkey("A4:C1:38:00:00:01").Should().Equal(Key);
    }

    [Fact]
    public async Task HydrateAsync_LoadsPreviouslyPersistedKeys()
    {
        var storage = new FakeObjectStorage();
        await storage.PutBytesAsync("bindkey/A4_C1_38_00_00_01", Key, new PutOptions(Sensitive: true), default);

        var store = new ObjectStorageBindkeyStore(storage, NullLogger.Instance);
        store.GetBindkey(Mac).Should().BeNull("cache is empty before hydration");

        await store.HydrateAsync(default);

        store.GetBindkey(Mac).Should().Equal(Key);
    }

    [Fact]
    public async Task RemoveBindkeyAsync_ClearsStorageAndCache()
    {
        var storage = new FakeObjectStorage();
        var store = new ObjectStorageBindkeyStore(storage, NullLogger.Instance);
        await store.SetBindkeyAsync(Mac, Key, default);

        await store.RemoveBindkeyAsync(Mac, default);

        store.GetBindkey(Mac).Should().BeNull();
        storage.Written.Should().NotContainKey("bindkey/A4_C1_38_00_00_01");
    }

    [Fact]
    public void GetBindkey_BeforeHydration_ReturnsNull_NeverBlocks()
    {
        var store = new ObjectStorageBindkeyStore(new FakeObjectStorage(), NullLogger.Instance);
        store.GetBindkey(Mac).Should().BeNull();
    }

    [Fact]
    public void GetBindkey_WithNoStorageGranted_DegradesGracefully()
    {
        var store = new ObjectStorageBindkeyStore(storage: null, NullLogger.Instance);
        store.GetBindkey(Mac).Should().BeNull();
    }

    private sealed class FakeObjectStorage : IObjectStorage
    {
        public ConcurrentDictionary<string, byte[]> Written { get; } = new();
        public bool LastPutSensitive { get; private set; }

        public Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
        {
            Written[key] = data.ToArray();
            LastPutSensitive = options?.Sensitive ?? false;
            return Task.CompletedTask;
        }

        public Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(Written.TryGetValue(key, out var v) ? v : null);

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(Written.TryRemove(key, out _));

        public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var key in Written.Keys)
            {
                if (keyPrefix is null || key.StartsWith(keyPrefix, StringComparison.Ordinal))
                {
                    yield return key;
                }
            }
            await Task.CompletedTask;
        }

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default) => Task.FromResult(Written.ContainsKey(key));
        public Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default) => Task.FromResult<ObjectMetadata?>(null);
        public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default) => Task.FromResult<Stream?>(null);
        public Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default) => Task.CompletedTask;
        public ObjectStorageLimits Limits => throw new NotSupportedException();
    }
}
