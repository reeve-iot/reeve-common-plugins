using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Cast;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastLeaseRetryTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(40);

    private sealed class SwitchableOwnership : IPluginConnectionOwnership
    {
        private int acquires;
        public bool IsMultiReplica => true;
        public volatile bool Granting;
        public volatile bool ThrowAlways;
        public volatile Func<Exception> Failure = () => new InvalidOperationException("The lease store is unavailable.");
        public TimeSpan ReleaseDelay { get; set; }
        private int throwing;
        public ConcurrentQueue<string> Events { get; } = new();
        public int Acquires => Volatile.Read(ref acquires);
        public ConcurrentQueue<Lease> Leases { get; } = new();
        public Lease? Latest => Leases.LastOrDefault();

        public void ThrowNext(int count) => Volatile.Write(ref throwing, count);

        private bool TakeThrow()
        {
            while (true)
            {
                var n = Volatile.Read(ref throwing);
                if (n <= 0) return false;
                if (Interlocked.CompareExchange(ref throwing, n - 1, n) == n) return true;
            }
        }

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref acquires);
            if (ThrowAlways || TakeThrow())
            {
                throw Failure();
            }

            if (!Granting)
            {
                return Task.FromResult<IPluginConnectionLease?>(null);
            }

            var lease = new Lease(resourceId, Events, Leases.Count + 1, ReleaseDelay);
            Leases.Enqueue(lease);
            Events.Enqueue($"acquire:{Leases.Count}");
            return Task.FromResult<IPluginConnectionLease?>(lease);
        }
    }

    private sealed class Lease(string id, ConcurrentQueue<string> events, int index, TimeSpan releaseDelay) : IPluginConnectionLease
    {
        private volatile bool lost;
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ResourceId => id;
        public Task Released => release.Task;
        public void SetLost() => lost = true;
        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(!lost);

        public async ValueTask DisposeAsync()
        {
            if (releaseDelay > TimeSpan.Zero) await Task.Delay(releaseDelay);
            events.Enqueue($"release:{index}");
            release.TrySetResult();
        }
    }

    private static (CastPlugin Plugin, SwitchableOwnership Ownership) Build(string? staticDevices = null)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(Substitute.For<IDeviceEventSink>());
        var ownership = new SwitchableOwnership();
        host.TryGet<IPluginConnectionOwnership>().Returns(ownership);

        var config = new Dictionary<string, string> { ["MdnsEnabled"] = "false" };
        if (staticDevices is not null)
        {
            config["StaticDevices"] = staticDevices;
        }

        var plugin = new CastPlugin(Guid.NewGuid(), config, host)
        {
            DeviceAuthenticator = CastTestPki.Default.Authenticator(),
            LeaseRetryInterval = Interval,
            OwnershipFenceInterval = TimeSpan.FromMilliseconds(50),
        };
        return (plugin, ownership);
    }

    private static async Task<int> DeviceCountAsync(CastPlugin plugin) =>
        (int)(await plugin.CollectAsync(default))["discoveredDeviceCount"]!;

    private static async Task WaitUntilAsync(Func<bool> condition, string what) =>
        await WaitUntilAsync(() => Task.FromResult(condition()), what);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!await condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    private static async Task WaitForSignalAsync(Task signal, string what)
    {
        try { await signal.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (TimeoutException) { throw new TimeoutException($"Timed out waiting for {what}."); }
    }

    [Fact]
    public async Task A_discovered_device_refused_at_first_connects_once_the_lease_is_granted()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var (plugin, ownership) = Build();
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", receiver.Port, "n");
        await WaitUntilAsync(() => ownership.Acquires >= 3, "the refused device to be retried");
        (await DeviceCountAsync(plugin)).Should().Be(0, "no lease, no connection");

        ownership.Granting = true;
        await WaitUntilAsync(async () => await DeviceCountAsync(plugin) == 1, "the device to connect once granted");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_static_host_refused_at_boot_connects_once_the_lease_is_granted()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var (plugin, ownership) = Build($"127.0.0.1:{receiver.Port}");

        await plugin.StartAsync(default);
        await WaitUntilAsync(() => ownership.Acquires >= 2, "the static device to be retried");
        (await DeviceCountAsync(plugin)).Should().Be(0);

        ownership.Granting = true;
        await WaitUntilAsync(async () => await DeviceCountAsync(plugin) == 1, "the static device to connect once granted");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task An_evicted_device_is_released_then_reconnects_when_the_lease_comes_back()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var (plugin, ownership) = Build();
        ownership.Granting = true;
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", receiver.Port, "n");
        (await DeviceCountAsync(plugin)).Should().Be(1);

        var first = ownership.Latest!;
        ownership.Granting = false;
        first.SetLost();
        await WaitForSignalAsync(first.Released, "the lost lease to be released before the device is retried");
        await WaitUntilAsync(async () => await DeviceCountAsync(plugin) == 0, "the eviction");

        var refusedSoFar = ownership.Acquires;
        await WaitUntilAsync(() => ownership.Acquires >= refusedSoFar + 2, "the evicted device to be retried while refused");

        ownership.Granting = true;
        await WaitUntilAsync(async () => await DeviceCountAsync(plugin) == 1, "the evicted device to reconnect");
        ownership.Leases.Should().HaveCount(2, "one fresh lease for the reconnect, none held in between");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Rediscovery_while_a_retry_is_pending_does_not_acquire_a_second_time()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var (plugin, ownership) = Build();
        plugin.LeaseRetryInterval = TimeSpan.FromHours(1);
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", receiver.Port, "n");

        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", receiver.Port, "n");
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", receiver.Port, "n");

        ownership.Acquires.Should().Be(1, "the pending retry loop is the only caller that acquires for the device");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_refused_device_is_retried_on_the_interval_and_not_in_a_tight_loop()
    {
        var (plugin, ownership) = Build();
        plugin.LeaseRetryInterval = TimeSpan.FromMilliseconds(200);
        await plugin.StartAsync(default);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", 1, "n");

        await WaitUntilAsync(() => ownership.Acquires >= 3, "two retries");

        System.Diagnostics.Stopwatch.GetElapsedTime(started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(370), "one attempt per interval, never a spin");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_stopped_plugin_stops_retrying()
    {
        var (plugin, ownership) = Build();
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", 1, "n");
        await WaitUntilAsync(() => ownership.Acquires >= 2, "the device to be retried");

        await plugin.StopAsync(default);
        var atStop = ownership.Acquires;
        ownership.Granting = true;
        await Task.Delay(TimeSpan.FromMilliseconds(Interval.TotalMilliseconds * 8));

        ownership.Acquires.Should().Be(atStop, "no acquire happens after the plugin stopped");
        ownership.Leases.Should().BeEmpty("a stopped plugin never takes a lease it would not release");
    }

    [Fact]
    public async Task A_first_acquire_that_throws_is_retried_and_connects_within_the_interval()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var (plugin, ownership) = Build();
        ownership.Granting = true;
        ownership.ThrowNext(1);
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", receiver.Port, "n");

        await WaitUntilAsync(async () => await DeviceCountAsync(plugin) == 1, "the device to connect after the failed first acquire");
        ownership.Acquires.Should().BeGreaterThanOrEqualTo(2);

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_static_device_whose_first_acquire_throws_connects_within_the_interval()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var (plugin, ownership) = Build($"127.0.0.1:{receiver.Port}");
        ownership.Granting = true;
        ownership.ThrowNext(1);

        await plugin.StartAsync(default);

        await WaitUntilAsync(async () => await DeviceCountAsync(plugin) == 1, "the static device to connect after the failed first acquire");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task An_acquire_that_keeps_throwing_is_retried_on_the_interval_and_not_in_a_tight_loop()
    {
        var (plugin, ownership) = Build();
        plugin.LeaseRetryInterval = TimeSpan.FromMilliseconds(200);
        ownership.Granting = true;
        ownership.ThrowAlways = true;
        await plugin.StartAsync(default);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", 1, "n");

        await WaitUntilAsync(() => ownership.Acquires >= 3, "two retries");

        System.Diagnostics.Stopwatch.GetElapsedTime(started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(370), "a throw costs one attempt per interval, never a spin");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task The_lost_lease_is_released_before_the_device_is_reacquired()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var (plugin, ownership) = Build();
        ownership.ReleaseDelay = TimeSpan.FromMilliseconds(400);
        ownership.Granting = true;
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", receiver.Port, "n");
        (await DeviceCountAsync(plugin)).Should().Be(1);

        ownership.Latest!.SetLost();
        await WaitUntilAsync(() => ownership.Leases.Count == 2, "the device to be reacquired");

        var events = ownership.Events.ToList();
        events.IndexOf("release:1").Should().BeGreaterThanOrEqualTo(0)
            .And.BeLessThan(events.IndexOf("acquire:2"), "the lost lease is released before a new one is taken");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_cancellation_that_is_not_the_plugin_stopping_is_retried_like_any_other_error()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var (plugin, ownership) = Build();
        ownership.Granting = true;
        ownership.Failure = () => new OperationCanceledException("a host-side timeout");
        ownership.ThrowNext(2);
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync("dev1", "127.0.0.1", receiver.Port, "n");

        await WaitUntilAsync(async () => await DeviceCountAsync(plugin) == 1, "the device to connect after the host-side cancellations");
        ownership.Acquires.Should().BeGreaterThanOrEqualTo(3);

        await plugin.StopAsync(default);
    }
}
