using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeChannelNumbersTests
{
    [Fact]
    public async Task A_first_sight_numbers_switches_in_object_id_order_from_zero()
    {
        var numbers = new ESPHomeChannelNumbers(new InMemoryObjectStorage(), NullLogger.Instance);

        var map = await numbers.ResolveAsync("node", ["c", "a", "b"], default);

        map.Should().Equal(new Dictionary<string, int> { ["a"] = 0, ["b"] = 1, ["c"] = 2 });
    }

    [Fact]
    public async Task A_new_switch_never_moves_an_existing_number_even_when_it_sorts_between_them()
    {
        var numbers = new ESPHomeChannelNumbers(new InMemoryObjectStorage(), NullLogger.Instance);
        await numbers.ResolveAsync("node", ["a", "c"], default);

        var map = await numbers.ResolveAsync("node", ["a", "b", "c"], default);

        map.Should().Equal(new Dictionary<string, int> { ["a"] = 0, ["b"] = 2, ["c"] = 1 });
    }

    [Fact]
    public async Task A_removed_switchs_number_is_not_reused_and_is_returned_to_it_on_return()
    {
        var numbers = new ESPHomeChannelNumbers(new InMemoryObjectStorage(), NullLogger.Instance);
        await numbers.ResolveAsync("node", ["a", "b", "c"], default);

        var withoutB = await numbers.ResolveAsync("node", ["a", "c", "d"], default);
        var bReturns = await numbers.ResolveAsync("node", ["a", "b", "c", "d"], default);

        withoutB["c"].Should().Be(2, "removing a switch renumbers nobody");
        withoutB["d"].Should().Be(3, "the gap left by b belongs to b");
        bReturns["b"].Should().Be(1);
    }

    [Fact]
    public async Task Numbers_survive_a_restart_through_object_storage()
    {
        var storage = new InMemoryObjectStorage();
        await new ESPHomeChannelNumbers(storage, NullLogger.Instance).ResolveAsync("node", ["a", "c"], default);

        var afterRestart = await new ESPHomeChannelNumbers(storage, NullLogger.Instance).ResolveAsync("node", ["a", "b", "c"], default);

        afterRestart.Should().Equal(new Dictionary<string, int> { ["a"] = 0, ["b"] = 2, ["c"] = 1 });
    }

    [Fact]
    public async Task A_replica_taking_over_a_node_adopts_the_numbers_the_previous_owner_stored()
    {
        var storage = new InMemoryObjectStorage();
        var previousOwner = new ESPHomeChannelNumbers(storage, NullLogger.Instance);
        var newOwner = new ESPHomeChannelNumbers(storage, NullLogger.Instance);
        await newOwner.ResolveAsync("node", ["a"], default);
        await previousOwner.ResolveAsync("node", ["a", "b"], default);

        var map = await newOwner.ResolveAsync("node", ["a", "b", "c"], default);

        map.Should().Equal(new Dictionary<string, int> { ["a"] = 0, ["b"] = 1, ["c"] = 2 });
    }

    [Fact]
    public async Task An_id_numbered_during_a_failed_write_does_not_share_a_number_with_a_stored_one()
    {
        var storage = new InMemoryObjectStorage { FailWrites = true };
        var unsaved = new ESPHomeChannelNumbers(storage, NullLogger.Instance);
        await unsaved.ResolveAsync("node", ["a"], default);
        storage.FailWrites = false;
        await new ESPHomeChannelNumbers(storage, NullLogger.Instance).ResolveAsync("node", ["x"], default);

        var map = await unsaved.ResolveAsync("node", ["a", "x"], default);

        map["x"].Should().Be(0, "the stored number wins");
        map.Values.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Nodes_are_numbered_independently()
    {
        var numbers = new ESPHomeChannelNumbers(new InMemoryObjectStorage(), NullLogger.Instance);
        await numbers.ResolveAsync("one", ["a", "b"], default);

        var other = await numbers.ResolveAsync("two", ["b"], default);

        other["b"].Should().Be(0);
    }

    [Fact]
    public async Task A_storage_fault_neither_throws_nor_loses_the_numbers_and_the_write_is_retried()
    {
        var storage = new InMemoryObjectStorage { FailWrites = true };
        var numbers = new ESPHomeChannelNumbers(storage, NullLogger.Instance);

        var first = await numbers.ResolveAsync("node", ["a", "b"], default);
        storage.FailWrites = false;
        var second = await numbers.ResolveAsync("node", ["a", "b"], default);

        second.Should().Equal(first);
        var restarted = await new ESPHomeChannelNumbers(storage, NullLogger.Instance).ResolveAsync("node", ["b", "a", "c"], default);
        restarted["a"].Should().Be(first["a"]);
        restarted["b"].Should().Be(first["b"]);
    }

    [Fact]
    public async Task Without_object_storage_numbers_still_hold_for_the_life_of_the_plugin()
    {
        var numbers = new ESPHomeChannelNumbers(storage: null, NullLogger.Instance);
        await numbers.ResolveAsync("node", ["a", "c"], default);

        var map = await numbers.ResolveAsync("node", ["a", "b", "c"], default);

        map["c"].Should().Be(1);
    }
}

internal sealed class InMemoryObjectStorage : IObjectStorage
{
    private readonly ConcurrentDictionary<string, byte[]> items = new();

    public bool FailWrites { get; set; }
    public bool FailReads { get; set; }
    public TaskCompletionSource? ReadGate { get; set; }

    public Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
    {
        if (FailWrites) throw new IOException("storage unavailable");
        items[key] = data.ToArray();
        return Task.CompletedTask;
    }

    public async Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default)
    {
        if (FailReads) throw new IOException("storage unavailable");
        var value = items.TryGetValue(key, out var stored) ? stored : null;
        if (ReadGate is { } gate) await gate.Task;
        return value;
    }

    public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => Task.FromResult(items.TryRemove(key, out _));

    public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var key in items.Keys.Where(k => keyPrefix is null || k.StartsWith(keyPrefix, StringComparison.Ordinal)))
            yield return key;
        await Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct = default) => Task.FromResult(items.ContainsKey(key));
    public Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default) => Task.FromResult<ObjectMetadata?>(null);
    public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default) => Task.FromResult<Stream?>(null);
    public Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default) => Task.CompletedTask;
    public ObjectStorageLimits Limits => throw new NotSupportedException();
}
