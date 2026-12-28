using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public sealed class DlnaRendererLifetimeTests
{
    private const string TvUrl = "http://192.0.2.50/desc.xml";
    private const string OtherUrl = "http://192.0.2.51/desc.xml";
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FenceInterval = TimeSpan.FromSeconds(30);

    private readonly StubRendererNetwork network = new();
    private readonly ManualTimeProvider clock = new();
    private readonly BrokenReleaseOwnership ownership = new();

    private DlnaPlugin Plugin(string mode = "StaticOnly", string statics = TvUrl, params string[] found) => new(
        Guid.NewGuid(),
        new Dictionary<string, string>
        {
            ["DiscoveryMode"] = mode, ["StaticRenderers"] = statics, ["ScanIntervalMinutes"] = "5", ["PollIntervalSeconds"] = "10",
        },
        new FakePluginHostServices().With<IHttpEgress>(network).With<IPluginConnectionOwnership>(ownership))
    {
        Clock = clock,
        HostGuard = new DlnaHostGuard((_, _) => Task.FromResult<System.Net.IPAddress[]>([]), TimeSpan.FromSeconds(1)),
        SsdpSearch = _ => Task.FromResult<IReadOnlyList<string>>(found),
        OwnershipFenceInterval = FenceInterval,
        LeaseRetryInterval = TimeSpan.FromMilliseconds(10),
    };

    private static async Task<int> CountAsync(DlnaPlugin plugin) =>
        (int)(await plugin.CollectAsync(default))["discoveredRendererCount"]!;

    private Task DiscoveredAsync() => clock.WhenArmedAtAsync(clock.GetUtcNow() + ScanInterval);

    private async Task DiscoverAgainAsync()
    {
        clock.Advance(ScanInterval);
        await DiscoveredAsync();
    }

    [Theory]
    [InlineData("StaticOnly")]
    [InlineData("Both")]
    public async Task A_static_renderer_that_was_off_at_the_start_connects_once_it_answers(string mode)
    {
        network.SwitchOff();
        await using var plugin = Plugin(mode);
        await plugin.StartAsync(default);
        await DiscoveredAsync();
        (await CountAsync(plugin)).Should().Be(0);

        network.SwitchOn();
        await DiscoverAgainAsync();

        (await CountAsync(plugin)).Should().Be(1);
    }

    [Fact]
    public async Task A_renderer_known_by_two_addresses_is_not_reconnected_by_every_scan()
    {
        await using var plugin = Plugin("Both", statics: "http://tv.example/desc.xml", found: TvUrl);
        await plugin.StartAsync(default);
        await DiscoveredAsync();
        await DiscoverAgainAsync();
        await DiscoverAgainAsync();
        var settled = ownership.Acquired;

        await DiscoverAgainAsync();
        await DiscoverAgainAsync();

        ownership.Acquired.Should().Be(settled);
    }

    [Fact]
    public async Task A_renderer_announced_with_two_descriptions_is_not_reconnected_by_every_scan()
    {
        await using var plugin = Plugin("Both", statics: "", TvUrl, "http://192.0.2.50/other.xml");
        await plugin.StartAsync(default);
        await DiscoveredAsync();
        var settled = ownership.Acquired;

        await DiscoverAgainAsync();
        await DiscoverAgainAsync();

        ownership.Acquired.Should().Be(settled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Listed_renderers_that_swap_their_addresses_come_back(bool offMeanwhile)
    {
        network.UdnAt["192.0.2.50"] = "uuid:a";
        network.UdnAt["192.0.2.51"] = "uuid:b";
        await using var plugin = Plugin(statics: TvUrl + "," + OtherUrl);
        await plugin.StartAsync(default);
        await PolledAsync(renderers: 2);
        plugin.GetHealth().Message.Should().Be("2 renderers online");

        if (offMeanwhile)
        {
            network.SwitchOff();
            clock.Advance(PollInterval);
            await clock.WhenArmedAtAsync(clock.GetUtcNow() + PollInterval, 2);
            plugin.GetHealth().Message.Should().Be("0/2 renderers online");
            network.SwitchOn();
        }

        network.UdnAt["192.0.2.50"] = "uuid:b";
        network.UdnAt["192.0.2.51"] = "uuid:a";
        for (var scan = 0; scan < 3; scan++)
        {
            clock.Advance(ScanInterval);
            await PolledAsync(renderers: 2);
        }

        plugin.GetHealth().Message.Should().Be("2 renderers online");
        await plugin.SendDeviceCommandAsync(
            "uuid:a", DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play)), default);
        network.CommandedHosts.Should().Equal("192.0.2.51");
    }

    [Fact]
    public async Task A_listed_renderer_that_moves_to_another_listed_address_comes_back()
    {
        network.UdnAt["192.0.2.50"] = "uuid:a";
        network.UdnAt["192.0.2.51"] = null;
        await using var plugin = Plugin(statics: TvUrl + "," + OtherUrl);
        await plugin.StartAsync(default);
        await PolledAsync(renderers: 1);

        network.UdnAt["192.0.2.50"] = null;
        network.UdnAt["192.0.2.51"] = "uuid:a";
        clock.Advance(PollInterval);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + PollInterval);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        clock.Advance(ScanInterval);
        await PolledAsync(renderers: 1);

        plugin.GetHealth().Message.Should().Be("1 renderers online");
    }

    private async Task PolledAsync(int renderers)
    {
        await DiscoveredAsync();
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + PollInterval, renderers);
    }

    [Fact]
    public async Task A_renderer_silent_for_a_day_is_dropped_and_connects_again_once_it_answers()
    {
        await using var plugin = Plugin();
        await plugin.StartAsync(default);
        await DiscoveredAsync();
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + PollInterval);
        network.SwitchOff();
        clock.Advance(PollInterval);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + PollInterval);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);

        clock.Advance(TimeSpan.FromHours(24));
        await DiscoveredAsync();
        (await CountAsync(plugin)).Should().Be(0);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);

        network.SwitchOn();
        await DiscoverAgainAsync();
        (await CountAsync(plugin)).Should().Be(1);
    }

    [Fact]
    public async Task A_lease_that_cannot_be_released_does_not_keep_the_other_renderers_from_being_released()
    {
        var plugin = Plugin(statics: "");
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(StubRendererNetwork.Tv, volumeMax: 100);
        await plugin.ConnectToDeviceAsync(StubRendererNetwork.Tv with { Udn = "uuid:radio" }, volumeMax: 100);
        ownership.BreakReleases();

        var stop = () => plugin.StopAsync(default);

        await stop.Should().NotThrowAsync();
        ownership.ReleaseAttempts.Should().BeEquivalentTo("uuid:tv", "uuid:radio");
    }

    [Fact]
    public async Task A_renderer_whose_lost_lease_cannot_be_released_connects_again()
    {
        await using var plugin = Plugin(statics: "");
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(StubRendererNetwork.Tv, volumeMax: 100);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + FenceInterval);
        ownership.BreakReleases();
        ownership.LoseLeases();

        clock.Advance(FenceInterval);

        await ownership.AcquiredAgain;
    }

    private sealed class BrokenReleaseOwnership : IPluginConnectionOwnership
    {
        private readonly TaskCompletionSource acquiredAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool broken;
        private volatile int generation;
        private int acquired;

        public bool IsMultiReplica => true;
        public int Acquired => Volatile.Read(ref acquired);
        public ConcurrentQueue<string> ReleaseAttempts { get; } = new();
        public Task AcquiredAgain => acquiredAgain.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public void BreakReleases() => broken = true;

        public void LoseLeases() => generation = 1;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref acquired);
            if (generation > 0) acquiredAgain.TrySetResult();
            return Task.FromResult<IPluginConnectionLease?>(new Lease(this, resourceId, generation));
        }

        private sealed class Lease(BrokenReleaseOwnership owner, string resourceId, int taken) : IPluginConnectionLease
        {
            public string ResourceId => resourceId;

            public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult(taken == owner.generation);

            public ValueTask DisposeAsync()
            {
                owner.ReleaseAttempts.Enqueue(resourceId);
                return owner.broken ? throw new InvalidOperationException("The lease store is unavailable.") : ValueTask.CompletedTask;
            }
        }
    }
}
