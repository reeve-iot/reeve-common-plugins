using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeConnectionOwnershipTests
{
    private sealed class FakeOwnership(bool granted) : IPluginConnectionOwnership
    {
        public bool IsMultiReplica => true;
        public int Acquires { get; private set; }
        public FakeLease? LastLease { get; private set; }

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        {
            Acquires++;
            if (!granted)
            {
                return Task.FromResult<IPluginConnectionLease?>(null);
            }
            LastLease = new FakeLease(resourceId);
            return Task.FromResult<IPluginConnectionLease?>(LastLease);
        }
    }

    private sealed class FakeLease(string id) : IPluginConnectionLease
    {
        private volatile bool _lost;
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string ResourceId => id;
        public bool Disposed { get; private set; }

        public Task Released => release.Task;

        public void SetLost() => _lost = true;
        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(!_lost);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            release.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static ESPHomePlugin Plugin(IPluginHostServices host) =>
        new(Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, host);

    [Fact]
    public async Task Does_not_connect_when_another_replica_owns_the_device()
    {
        var host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        var ownership = new FakeOwnership(granted: false);
        host.TryGet<IPluginConnectionOwnership>().Returns(ownership);

        var plugin = Plugin(host);
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync("dev-owned-elsewhere", "127.0.0.1", 1, null);

        ownership.Acquires.Should().Be(1, "the plugin must consult the ownership lease before connecting");
        var diag = await plugin.CollectAsync(default);
        ((int)diag["discoveredNodeCount"]!).Should().Be(0,
            "a replica that does not own the device must not open a connection (the latent every-replica defect)");

        await plugin.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Connects_when_it_owns_the_device_and_releases_the_lease_on_stop()
    {
        await using var server = new MockESPHomeServer();
        server.Start();

        var host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        var ownership = new FakeOwnership(granted: true);
        host.TryGet<IPluginConnectionOwnership>().Returns(ownership);

        var plugin = Plugin(host);
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", server.Port, null);

        ownership.Acquires.Should().Be(1);
        ownership.LastLease.Should().NotBeNull("the owning replica acquires the lease");
        var diag = await plugin.CollectAsync(default);
        ((int)diag["discoveredNodeCount"]!).Should().Be(1, "the owning replica opens the connection");

        await plugin.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));

        ownership.LastLease!.Disposed.Should().BeTrue("stopping the plugin must release the ownership lease so a peer can reclaim it");
    }

    [Fact]
    public async Task Self_fences_and_disconnects_when_the_ownership_lease_is_lost()
    {
        await using var server = new MockESPHomeServer();
        server.Start();

        var host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        var ownership = new FakeOwnership(granted: true);
        host.TryGet<IPluginConnectionOwnership>().Returns(ownership);

        var plugin = Plugin(host);
        plugin.OwnershipFenceInterval = TimeSpan.FromMilliseconds(50);
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", server.Port, null);

        ((int)(await plugin.CollectAsync(default))["discoveredNodeCount"]!).Should().Be(1, "the owning replica connects");

        ownership.LastLease!.SetLost();

        await TestWaits.WaitUntilAsync(
            async () => ((int)(await plugin.CollectAsync(default))["discoveredNodeCount"]!) == 0,
            "the self-fence to evict the connection");
        await TestWaits.WaitForSignalAsync(ownership.LastLease!.Released,
            "the self-fence to release the lost ownership lease");

        ((int)(await plugin.CollectAsync(default))["discoveredNodeCount"]!).Should().Be(0,
            "a replica that loses its ownership lease must disconnect so a peer can take over (no orphaned double connection)");
        ownership.LastLease!.Disposed.Should().BeTrue("the lost lease is released on self-fence so a peer reclaims immediately");

        await plugin.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_known_node_seen_at_a_new_address_is_reconnected_there()
    {
        await using var oldAddress = new MockESPHomeServer();
        oldAddress.Start();
        await using var newAddress = new MockESPHomeServer();
        newAddress.Start();

        var host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        var ownership = new FakeOwnership(granted: true);
        host.TryGet<IPluginConnectionOwnership>().Returns(ownership);

        var plugin = Plugin(host);
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", oldAddress.Port, null);
        await TestWaits.WaitForHandshakeAsync(oldAddress);
        var firstLease = ownership.LastLease!;

        // A node that really moved has left its old address, so the live connection there drops first; a node
        // whose connection is still up is not moved by an (unauthenticated) advertisement.
        await oldAddress.DisposeAsync();
        await TestWaits.WaitUntilAsync(
            async () => ((IList<object?>)(await plugin.CollectAsync(default))["connectedNodeIds"]!).Count == 0,
            "the connection to the old address to drop");

        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", newAddress.Port, null);
        await TestWaits.WaitForHandshakeAsync(newAddress);

        newAddress.ReceivedMessages.OfType<SubscribeStatesRequest>().Should().NotBeEmpty("the node is dialled at the address discovery reported last");
        ((int)(await plugin.CollectAsync(default))["discoveredNodeCount"]!).Should().Be(1);
        firstLease.Disposed.Should().BeTrue("the connection to the old address is closed");

        await plugin.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Connects_normally_when_no_ownership_facade_is_present()
    {
        await using var server = new MockESPHomeServer();
        server.Start();

        var host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);

        var plugin = Plugin(host);
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", server.Port, null);

        var diag = await plugin.CollectAsync(default);
        ((int)diag["discoveredNodeCount"]!).Should().Be(1, "with no facade the plugin connects directly");

        await plugin.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }
}
