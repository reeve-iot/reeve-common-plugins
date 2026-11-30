using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaRendererTests
{
    private static System.Net.Http.HttpClient Client(FakePluginHostServices host) =>
        host.TryGet<IHttpEgress>()?.CreateHttpClient(new PluginHttpClientOptions())
        ?? new System.Net.Http.HttpClient();

    [Fact]
    public async Task Poll_cycle_pushes_discovery_then_canonical_state()
    {
        await using var renderer = new MockUpnpRenderer { Volume = 55, TransportState = "PLAYING" };
        var host = new FakePluginHostServices();

        var desc = new RendererDescription("uuid:mock-1", "Mock Renderer",
            $"http://127.0.0.1:{renderer.Port}/AVTransport/control",
            $"http://127.0.0.1:{renderer.Port}/RenderingControl/control");

        var r = new DlnaRenderer(desc, new DlnaSoapInvoker(Client(host)), host,
            lease: null, NullLogger.Instance, volumeMax: 100, TimeProvider.System,
            onLeaseLost: () => Task.CompletedTask);

        await r.PollOnceAsync(default);

        host.DeviceEventSink.Discovered.Should().HaveCount(1);
        host.DeviceEventSink.Discovered.Single().Should().BeOfType<DiscoveredMediaPlayerDevice>();
        var discovered = (DiscoveredMediaPlayerDevice)host.DeviceEventSink.Discovered.Single();
        discovered.SourceId.Should().Be("uuid:mock-1");
        discovered.FriendlyName.Should().Be("Mock Renderer");

        host.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(1);
        var change = host.DeviceEventSink.CanonicalStateChanges.Single();
        change.DeviceSourceId.Should().Be("uuid:mock-1");
        change.State.Should().BeOfType<MediaPlayerDevice>();
        var player = (MediaPlayerDevice)change.State;
        player.State.Should().Be(MediaPlayerStateTokens.Playing);
        player.Volume.Should().Be(55);

        host.DeviceEventSink.AvailabilityChanges.Should().ContainSingle(a => a.Online);
    }

    [Fact]
    public async Task Discovery_is_emitted_only_once_across_multiple_polls()
    {
        await using var renderer = new MockUpnpRenderer { Volume = 30, TransportState = "STOPPED" };
        var host = new FakePluginHostServices();

        var desc = new RendererDescription("uuid:mock-2", "Mock Renderer 2",
            $"http://127.0.0.1:{renderer.Port}/AVTransport/control",
            $"http://127.0.0.1:{renderer.Port}/RenderingControl/control");

        var r = new DlnaRenderer(desc, new DlnaSoapInvoker(Client(host)), host,
            lease: null, NullLogger.Instance, volumeMax: 100, TimeProvider.System,
            onLeaseLost: () => Task.CompletedTask);

        await r.PollOnceAsync(default);
        await r.PollOnceAsync(default);
        await r.PollOnceAsync(default);

        host.DeviceEventSink.Discovered.Should().HaveCount(1);
        host.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(3);
    }

    [Fact]
    public async Task Renderer_without_rendering_control_omits_volume_and_mute()
    {
        await using var renderer = new MockUpnpRenderer { Volume = 30, TransportState = "PLAYING" };
        var host = new FakePluginHostServices();

        var desc = new RendererDescription("uuid:mock-3", "Audio Renderer",
            $"http://127.0.0.1:{renderer.Port}/AVTransport/control",
            RenderingControlControlUrl: "");

        var r = new DlnaRenderer(desc, new DlnaSoapInvoker(Client(host)), host,
            lease: null, NullLogger.Instance, volumeMax: 100, TimeProvider.System,
            onLeaseLost: () => Task.CompletedTask);

        await r.PollOnceAsync(default);

        host.DeviceEventSink.Discovered.Should().HaveCount(1);
        var discovered = (DiscoveredMediaPlayerDevice)host.DeviceEventSink.Discovered.Single();
        discovered.Volume.Should().BeNull("renderer without RenderingControl has no volume");
        discovered.IsMuted.Should().BeNull("renderer without RenderingControl has no mute");
    }

    [Fact]
    public async Task Poll_marks_offline_on_transition_from_online_to_error()
    {
        var host = new FakePluginHostServices();

        var renderer = new MockUpnpRenderer { Volume = 20, TransportState = "PLAYING" };
        var port = renderer.Port;

        var desc = new RendererDescription("uuid:mock-transition", "Transition Renderer",
            $"http://127.0.0.1:{port}/AVTransport/control",
            $"http://127.0.0.1:{port}/RenderingControl/control");

        var r = new DlnaRenderer(desc, new DlnaSoapInvoker(Client(host)), host,
            lease: null, NullLogger.Instance, volumeMax: 100, TimeProvider.System,
            onLeaseLost: () => Task.CompletedTask);

        await r.PollOnceAsync(default);
        r.Online.Should().BeTrue();
        host.DeviceEventSink.AvailabilityChanges.Should().ContainSingle(a => a.Online);

        await renderer.DisposeAsync();
        await r.PollOnceAsync(default);

        r.Online.Should().BeFalse();
        host.DeviceEventSink.AvailabilityChanges.Should().Contain(a => !a.Online,
            "a poll failure after being online must emit an offline availability event");
    }

    [Fact]
    public async Task Poll_never_online_device_emits_no_availability_change()
    {
        var host = new FakePluginHostServices();
        var unusedPort = GetFreePort();
        var desc = new RendererDescription("uuid:mock-offline", "Offline Renderer",
            $"http://127.0.0.1:{unusedPort}/AVTransport/control",
            $"http://127.0.0.1:{unusedPort}/RenderingControl/control");

        var badClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        var r = new DlnaRenderer(desc, new DlnaSoapInvoker(badClient), host,
            lease: null, NullLogger.Instance, volumeMax: 100, TimeProvider.System,
            onLeaseLost: () => Task.CompletedTask);

        await r.PollOnceAsync(default);

        r.Online.Should().BeFalse();
        host.DeviceEventSink.AvailabilityChanges.Should().BeEmpty(
            "a renderer that was never online should not emit an offline event on first failure");
    }

    [Fact]
    public async Task Command_for_absent_RenderingControl_throws()
    {
        var host = new FakePluginHostServices();
        var desc = new RendererDescription(
            "uuid:no-rc", "Display Only",
            "http://127.0.0.1:1/AVTransport/control",
            RenderingControlControlUrl: "");
        var r = new DlnaRenderer(desc, new DlnaSoapInvoker(new System.Net.Http.HttpClient()), host,
            lease: null, NullLogger.Instance, volumeMax: 100, TimeProvider.System,
            onLeaseLost: () => Task.CompletedTask);

        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer,
            DeviceCommandValue.Number("mediaplayer.volume", 50));

        var act = () => r.SendTypedCommandAsync(cmd, default);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*RenderingControl*");
    }

    private static int GetFreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }
}
