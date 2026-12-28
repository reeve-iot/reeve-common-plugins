using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public sealed class DlnaTimeoutTests
{
    private const string UnreachableHost = "192.0.2.1";
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FenceInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    private static TaskCanceledException RequestTimeout() => new("The request timed out.", new TimeoutException());

    private static async Task<int> RendererCountAsync(DlnaPlugin plugin) =>
        (int)(await plugin.CollectAsync(default))["discoveredRendererCount"]!;

    [Fact]
    public async Task A_description_fetch_that_times_out_skips_only_that_renderer_and_the_next_scan_still_runs()
    {
        await using var device = new MockUpnpRenderer();
        var clock = new ManualTimeProvider();
        var scans = new SemaphoreSlim(0);
        var host = new FakePluginHostServices()
            .With<IHttpEgress>(new HostTimingOutEgress(UnreachableHost));
        var plugin = new DlnaPlugin(Guid.NewGuid(), SsdpScanConfig(), host)
        {
            Clock = clock,
            SsdpSearch = _ =>
            {
                scans.Release();
                return Task.FromResult<IReadOnlyList<string>>(
                    [$"http://{UnreachableHost}:8200/rootDesc.xml", device.DescriptionUrl]);
            },
        };
        await plugin.StartAsync(default);
        try
        {
            (await scans.WaitAsync(Guard)).Should().BeTrue();
            await clock.WhenArmedAtAsync(clock.GetUtcNow() + ScanInterval);
            (await RendererCountAsync(plugin)).Should().Be(1, "the reachable renderer in the same scan still connects");

            clock.Advance(ScanInterval);
            (await scans.WaitAsync(Guard)).Should().BeTrue("the scan loop runs its next scan");
        }
        finally
        {
            await plugin.StopAsync(default);
        }
    }

    [Fact]
    public async Task A_scan_that_times_out_does_not_end_the_scan_loop()
    {
        var clock = new ManualTimeProvider();
        var scans = new SemaphoreSlim(0);
        var calls = 0;
        var host = new FakePluginHostServices()
            .With<IHttpEgress>(new FakeHttpEgress());
        var plugin = new DlnaPlugin(Guid.NewGuid(), SsdpScanConfig(), host)
        {
            Clock = clock,
            SsdpSearch = _ =>
            {
                scans.Release();
                return Interlocked.Increment(ref calls) == 1
                    ? throw RequestTimeout()
                    : Task.FromResult<IReadOnlyList<string>>([]);
            },
        };
        await plugin.StartAsync(default);
        try
        {
            (await scans.WaitAsync(Guard)).Should().BeTrue();
            await clock.WhenArmedAtAsync(clock.GetUtcNow() + ScanInterval);

            clock.Advance(ScanInterval);
            (await scans.WaitAsync(Guard)).Should().BeTrue("a timed-out scan is a failed scan, not the loop's cancellation");
        }
        finally
        {
            await plugin.StopAsync(default);
        }
    }

    [Fact]
    public async Task An_ownership_probe_that_times_out_evicts_the_renderer_and_releases_its_lease()
    {
        await using var device = new MockUpnpRenderer();
        var clock = new ManualTimeProvider();
        var lease = new TimingOutProbeLease("uuid:mock-1");
        var host = new FakePluginHostServices()
            .With<IHttpEgress>(new FakeHttpEgress())
            .With<IPluginConnectionOwnership>(new SingleLeaseOwnership(lease));
        var config = new Dictionary<string, string>
        {
            ["DiscoveryMode"] = "StaticOnly",
            ["PollIntervalSeconds"] = "60",
        };
        var plugin = new DlnaPlugin(Guid.NewGuid(), config, host)
        {
            Clock = clock,
            OwnershipFenceInterval = FenceInterval,
            LeaseRetryInterval = TimeSpan.FromHours(1),
        };
        await plugin.StartAsync(default);
        try
        {
            var desc = new RendererDescription("uuid:mock-1", "Mock Renderer",
                $"http://127.0.0.1:{device.Port}/rootDesc.xml",
                $"http://127.0.0.1:{device.Port}/AVTransport/control",
                $"http://127.0.0.1:{device.Port}/RenderingControl/control");
            await plugin.ConnectToDeviceAsync(desc, volumeMax: 100);
            await clock.WhenArmedAtAsync(clock.GetUtcNow() + FenceInterval);
            (await RendererCountAsync(plugin)).Should().Be(1);

            clock.Advance(FenceInterval);
            await lease.Released.WaitAsync(Guard);
            (await RendererCountAsync(plugin)).Should().Be(0, "a probe that times out counts as a lost lease");
        }
        finally
        {
            await plugin.StopAsync(default);
        }
    }

    [Fact]
    public async Task Stopping_while_a_scan_is_in_flight_ends_the_scan_loop_without_throwing()
    {
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakePluginHostServices()
            .With<IHttpEgress>(new FakeHttpEgress());
        var plugin = new DlnaPlugin(Guid.NewGuid(), SsdpScanConfig(), host)
        {
            Clock = new ManualTimeProvider(),
            SsdpSearch = async ct =>
            {
                scanStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return [];
            },
        };
        await plugin.StartAsync(default);
        await scanStarted.Task.WaitAsync(Guard);

        var stop = () => plugin.StopAsync(default).WaitAsync(Guard);

        await stop.Should().NotThrowAsync("cancelling the in-flight scan is the loop's own shutdown");
    }

    private static Dictionary<string, string> SsdpScanConfig() => new()
    {
        ["DiscoveryMode"] = "Both",
        ["ScanIntervalMinutes"] = "5",
        ["PollIntervalSeconds"] = "60",
    };

    private sealed class HostTimingOutEgress(string timingOutHost) : IHttpEgress
    {
        public System.Net.Http.HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) =>
            new(new Handler(timingOutHost) { InnerHandler = new System.Net.Http.HttpClientHandler() });

        private sealed class Handler(string timingOutHost) : System.Net.Http.DelegatingHandler
        {
            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
                System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
                request.RequestUri?.Host == timingOutHost
                    ? throw RequestTimeout()
                    : base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class TimingOutProbeLease(string resourceId) : IPluginConnectionLease
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ResourceId => resourceId;
        public Task Released => released.Task;
        public Task<bool> IsStillOwnedAsync(CancellationToken ct = default) => throw RequestTimeout();

        public ValueTask DisposeAsync()
        {
            released.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SingleLeaseOwnership(IPluginConnectionLease lease) : IPluginConnectionOwnership
    {
        private int handedOut;
        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken ct = default) =>
            Task.FromResult(Interlocked.Exchange(ref handedOut, 1) == 0 ? lease : null);
    }
}
