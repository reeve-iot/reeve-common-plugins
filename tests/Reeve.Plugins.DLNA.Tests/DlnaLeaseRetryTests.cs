using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public sealed class DlnaLeaseRetryTests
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

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref acquires);
            if (ThrowAlways || TakeThrow())
            {
                throw Failure();
            }

            if (!Granting) return Task.FromResult<IPluginConnectionLease?>(null);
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
        public Task<bool> IsStillOwnedAsync(CancellationToken ct = default) => Task.FromResult(!lost);

        public async ValueTask DisposeAsync()
        {
            if (releaseDelay > TimeSpan.Zero) await Task.Delay(releaseDelay);
            events.Enqueue($"release:{index}");
            release.TrySetResult();
        }
    }

    private static RendererDescription Desc(string udn) => new(
        udn, "Renderer",
        "http://127.0.0.1:1/rootDesc.xml",
        "http://127.0.0.1:1/AVTransport/control",
        "http://127.0.0.1:1/RenderingControl/control");

    private static (DlnaPlugin Plugin, SwitchableOwnership Ownership) Build(string? staticRenderer = null)
    {
        var ownership = new SwitchableOwnership();
        var host = new FakePluginHostServices()
            .With<IHttpEgress>(new FakeHttpEgress())
            .With<IPluginConnectionOwnership>(ownership);
        var config = new Dictionary<string, string>
        {
            ["DiscoveryMode"] = "StaticOnly",
            ["PollIntervalSeconds"] = "60",
        };
        if (staticRenderer is not null) config["StaticRenderers"] = staticRenderer;
        var plugin = new DlnaPlugin(Guid.NewGuid(), config, host)
        {
            LeaseRetryInterval = Interval,
            OwnershipFenceInterval = TimeSpan.FromMilliseconds(50),
        };
        return (plugin, ownership);
    }

    private static async Task<int> RendererCountAsync(DlnaPlugin plugin) =>
        (int)(await plugin.CollectAsync(default))["discoveredRendererCount"]!;

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!await condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(20);
        }
    }

    private static Task WaitUntilAsync(Func<bool> condition, string what) =>
        WaitUntilAsync(() => Task.FromResult(condition()), what);

    [Fact]
    public async Task A_renderer_refused_at_first_connects_once_the_lease_is_granted()
    {
        var (plugin, ownership) = Build();
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Desc("uuid:r1"), volumeMax: 100);
        await WaitUntilAsync(() => ownership.Acquires >= 3, "the refused renderer to be retried");
        (await RendererCountAsync(plugin)).Should().Be(0, "no lease, no connection");

        ownership.Granting = true;
        await WaitUntilAsync(async () => await RendererCountAsync(plugin) == 1, "the renderer to connect once granted");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_static_renderer_refused_at_boot_connects_once_the_lease_is_granted()
    {
        await using var renderer = new MockUpnpRenderer();
        var ownership = new SwitchableOwnership();
        var host = new FakePluginHostServices()
            .With<IHttpEgress>(new FakeHttpEgress())
            .With<IPluginConnectionOwnership>(ownership);
        var config = new Dictionary<string, string>
        {
            ["DiscoveryMode"] = "StaticOnly",
            ["StaticRenderers"] = renderer.DescriptionUrl,
            ["PollIntervalSeconds"] = "60",
        };
        var plugin = new DlnaPlugin(Guid.NewGuid(), config, host) { LeaseRetryInterval = Interval };

        await plugin.StartAsync(default);
        await WaitUntilAsync(() => ownership.Acquires >= 2, "the static renderer to be retried");
        (await RendererCountAsync(plugin)).Should().Be(0);

        ownership.Granting = true;
        await WaitUntilAsync(async () => await RendererCountAsync(plugin) == 1, "the static renderer to connect once granted");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task An_evicted_renderer_is_released_then_reconnects_when_the_lease_comes_back()
    {
        var (plugin, ownership) = Build();
        ownership.Granting = true;
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Desc("uuid:r1"), volumeMax: 100);
        (await RendererCountAsync(plugin)).Should().Be(1);

        var first = ownership.Latest!;
        ownership.Granting = false;
        first.SetLost();
        await first.Released.WaitAsync(TimeSpan.FromSeconds(20));
        await WaitUntilAsync(async () => await RendererCountAsync(plugin) == 0, "the eviction");

        var refusedSoFar = ownership.Acquires;
        await WaitUntilAsync(() => ownership.Acquires >= refusedSoFar + 2, "the evicted renderer to be retried while refused");

        ownership.Granting = true;
        await WaitUntilAsync(async () => await RendererCountAsync(plugin) == 1, "the evicted renderer to reconnect");
        ownership.Leases.Should().HaveCount(2, "one fresh lease for the reconnect, none held in between");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Rediscovery_while_a_retry_is_pending_does_not_acquire_a_second_time()
    {
        var (plugin, ownership) = Build();
        plugin.LeaseRetryInterval = TimeSpan.FromHours(1);
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Desc("uuid:r1"), volumeMax: 100);
        await plugin.ConnectToDeviceAsync(Desc("uuid:r1"), volumeMax: 100);
        await plugin.ConnectToDeviceAsync(Desc("uuid:r1"), volumeMax: 100);

        ownership.Acquires.Should().Be(1, "the pending retry loop is the only caller that acquires for the renderer");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_refused_renderer_is_retried_on_the_interval_and_not_in_a_tight_loop()
    {
        var (plugin, ownership) = Build();
        plugin.LeaseRetryInterval = TimeSpan.FromMilliseconds(200);
        await plugin.StartAsync(default);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await plugin.ConnectToDeviceAsync(Desc("uuid:r1"), volumeMax: 100);

        await WaitUntilAsync(() => ownership.Acquires >= 3, "two retries");

        System.Diagnostics.Stopwatch.GetElapsedTime(started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(370), "one attempt per interval, never a spin");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_stopped_plugin_stops_retrying()
    {
        var (plugin, ownership) = Build();
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Desc("uuid:r1"), volumeMax: 100);
        await WaitUntilAsync(() => ownership.Acquires >= 2, "the renderer to be retried");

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
        var (plugin, ownership) = Build();
        ownership.Granting = true;
        ownership.ThrowNext(1);
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Desc("uuid:r1"), volumeMax: 100);

        await WaitUntilAsync(async () => await RendererCountAsync(plugin) == 1, "the renderer to connect after the failed first acquire");
        ownership.Acquires.Should().BeGreaterThanOrEqualTo(2);

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_static_renderer_whose_first_acquire_throws_connects_within_the_interval()
    {
        await using var renderer = new MockUpnpRenderer();
        var (plugin, ownership) = Build(renderer.DescriptionUrl);
        ownership.Granting = true;
        ownership.ThrowNext(1);

        await plugin.StartAsync(default);

        await WaitUntilAsync(async () => await RendererCountAsync(plugin) == 1, "the static renderer to connect after the failed first acquire");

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
        await plugin.ConnectToDeviceAsync(Desc("uuid:r1"), volumeMax: 100);

        await WaitUntilAsync(() => ownership.Acquires >= 3, "two retries");

        System.Diagnostics.Stopwatch.GetElapsedTime(started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(370), "a throw costs one attempt per interval, never a spin");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task The_lost_lease_is_released_before_the_renderer_is_reacquired()
    {
        var (plugin, ownership) = Build();
        ownership.ReleaseDelay = TimeSpan.FromMilliseconds(400);
        ownership.Granting = true;
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Desc("uuid:r1"), volumeMax: 100);
        (await RendererCountAsync(plugin)).Should().Be(1);

        ownership.Latest!.SetLost();
        await WaitUntilAsync(() => ownership.Leases.Count == 2, "the renderer to be reacquired");

        var events = ownership.Events.ToList();
        events.IndexOf("release:1").Should().BeGreaterThanOrEqualTo(0)
            .And.BeLessThan(events.IndexOf("acquire:2"), "the lost lease is released before a new one is taken");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_cancellation_that_is_not_the_plugin_stopping_is_retried_like_any_other_error()
    {
        var (plugin, ownership) = Build();
        ownership.Granting = true;
        ownership.Failure = () => new OperationCanceledException("a host-side timeout");
        ownership.ThrowNext(2);
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Desc("uuid:r1"), volumeMax: 100);

        await WaitUntilAsync(async () => await RendererCountAsync(plugin) == 1, "the renderer to connect after the host-side cancellations");
        ownership.Acquires.Should().BeGreaterThanOrEqualTo(3);

        await plugin.StopAsync(default);
    }
}
