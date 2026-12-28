using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public sealed class DlnaPollingTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private static string? LastTransport(FakePluginHostServices host) =>
        (host.DeviceEventSink.CanonicalStateChanges.Last().State as MediaPlayerDevice)?.State;

    [Fact]
    public async Task A_running_renderer_polls_again_each_time_the_interval_elapses()
    {
        await using var device = new MockUpnpRenderer { TransportState = "PLAYING" };
        var host = new FakePluginHostServices();
        var clock = new ManualTimeProvider();
        var desc = new RendererDescription("uuid:mock-1", "Mock Renderer",
            $"http://127.0.0.1:{device.Port}/rootDesc.xml",
            $"http://127.0.0.1:{device.Port}/AVTransport/control",
            $"http://127.0.0.1:{device.Port}/RenderingControl/control");
        await using var renderer = new DlnaRenderer(desc, new DlnaSoapInvoker(new System.Net.Http.HttpClient()), host,
            lease: null, NullLogger.Instance, volumeMax: 100, clock, onLeaseLost: _ => Task.CompletedTask);

        _ = renderer.StartAsync(Interval, default);

        await clock.WhenArmedAtAsync(clock.GetUtcNow() + Interval);
        host.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(1);
        LastTransport(host).Should().Be(MediaPlayerStateTokens.Playing);

        device.TransportState = "STOPPED";
        clock.Advance(Interval);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + Interval);
        host.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(2);
        LastTransport(host).Should().Be(MediaPlayerStateTokens.Idle);

        device.TransportState = "PAUSED_PLAYBACK";
        clock.Advance(Interval);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + Interval);
        host.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(3);
        LastTransport(host).Should().Be(MediaPlayerStateTokens.Paused);
    }

    [Fact]
    public async Task A_poll_that_times_out_marks_the_renderer_offline_and_the_loop_keeps_polling()
    {
        await using var device = new MockUpnpRenderer { TransportState = "PLAYING" };
        var host = new FakePluginHostServices();
        var clock = new ManualTimeProvider();
        var egress = new TimingOutHttpEgress();
        var desc = new RendererDescription("uuid:mock-1", "Mock Renderer",
            $"http://127.0.0.1:{device.Port}/rootDesc.xml",
            $"http://127.0.0.1:{device.Port}/AVTransport/control",
            $"http://127.0.0.1:{device.Port}/RenderingControl/control");
        var renderer = new DlnaRenderer(desc, new DlnaSoapInvoker(egress.CreateHttpClient()), host,
            lease: null, NullLogger.Instance, volumeMax: 100, clock, onLeaseLost: _ => Task.CompletedTask);

        var loop = renderer.StartAsync(Interval, default);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + Interval);
        renderer.Online.Should().BeTrue();

        egress.StartTimingOut();
        clock.Advance(Interval);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + Interval);
        renderer.Online.Should().BeFalse("a timed-out poll is a failed poll");
        host.DeviceEventSink.AvailabilityChanges.Should().Contain(a => !a.Online);
        loop.IsCompleted.Should().BeFalse("a request timeout is not the loop's own cancellation");

        egress.StopTimingOut();
        device.TransportState = "STOPPED";
        clock.Advance(Interval);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + Interval);
        renderer.Online.Should().BeTrue();
        LastTransport(host).Should().Be(MediaPlayerStateTokens.Idle);

        await renderer.DisposeAsync();
        loop.IsCompleted.Should().BeTrue("disposing the renderer ends its poll loop");
    }
}
