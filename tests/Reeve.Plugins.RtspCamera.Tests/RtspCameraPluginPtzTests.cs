using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.RtspCamera.Onvif;
using Reeve.Plugins.Shared.Onvif;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class RtspCameraPluginPtzTests
{
    private static readonly Guid Instance = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly string SourceId = $"camera-{Instance}";

    private static Dictionary<string, string> Config(bool onvif = true)
    {
        var config = new Dictionary<string, string>
        {
            ["CameraName"] = "Nursery",
            ["StreamUrl"] = "rtsp://192.0.2.40:8554/stream1",
        };
        if (onvif)
        {
            config[CameraConfiguration.OnvifHostKey] = "192.0.2.40";
            config[CameraConfiguration.OnvifPortKey] = "8899";
            config[CameraConfiguration.OnvifUsernameKey] = "reeve";
            config[CameraConfiguration.OnvifPasswordKey] = "pass";
        }

        return config;
    }

    private static DeviceCommand Pan(double degrees)
        => DeviceCommand.Single(DeviceType.Camera, DeviceCommandValue.Number(PtzAxes.PanKey, degrees));

    private static async Task<RtspCameraPlugin> Start(
        FakeOnvifCamera camera, FakePluginHostServices host, bool onvif = true, bool granted = true,
        TimeSpan? reconcile = null)
    {
        if (granted)
        {
            host.With<IHttpEgress>(new FakeHttpEgress(camera));
        }

        var plugin = new RtspCameraPlugin(Instance, Config(onvif), host)
        {
            ReconcileInterval = reconcile ?? TimeSpan.FromHours(1),
            PtzFollowInterval = TimeSpan.FromMilliseconds(5),
        };
        await plugin.StartAsync(CancellationToken.None);
        return plugin;
    }

    private static async Task WaitUntil(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline && !condition())
        {
            await Task.Delay(5);
        }

        condition().Should().BeTrue(because);
    }

    private static DiscoveredCameraDevice? Declared(FakePluginHostServices host) => Declared(host.DeviceEventSink);

    private static DiscoveredCameraDevice? Declared(RecordingDeviceEventSink sink)
        => sink.Discovered.LastOrDefault() as DiscoveredCameraDevice;

    private static IEnumerable<CameraDevice> States(FakePluginHostServices host)
        => host.DeviceEventSink.CanonicalStateChanges.Select(c => c.State).OfType<CameraDevice>();

    [Fact]
    public async Task A_camera_with_an_absolute_position_gets_the_pad_and_reports_where_it_points()
    {
        var host = new FakePluginHostServices();
        await using var plugin = await Start(new FakeOnvifCamera { Absolute = true }, host);

        await WaitUntil(() => Declared(host)?.Pan is not null, "the camera's range arrives off the start path");

        var declared = Declared(host)!;
        declared.Pan.Should().BeEquivalentTo(new { IsControllable = true, MinValue = -180d, MaxValue = 180d });
        declared.Tilt.Should().BeEquivalentTo(new { IsControllable = true, MinValue = -45d, MaxValue = 90d });
        declared.PtzMoving.Should().BeEquivalentTo(new { IsControllable = false });

        await WaitUntil(() => States(host).Any(s => s.Pan is not null), "the position is published");
        var state = States(host).Last(s => s.Pan is not null);
        (state.Pan, state.Tilt, state.PtzMoving).Should().Be((90d, 18d, false));
        plugin.SupportsTypedCommands.Should().BeTrue();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task Publishes_nothing_about_the_camera_until_it_has_asked_whether_it_can_pan_and_tilt()
    {
        var host = new FakePluginHostServices();
        await using var plugin = await Start(new FakeOnvifCamera { Absolute = true }, host);

        await WaitUntil(() => States(host).Any(), "the camera is published once it has answered");

        host.DeviceEventSink.Discovered.OfType<DiscoveredCameraDevice>().Should().NotBeEmpty().And.OnlyContain(d => d.Pan != null);
        States(host).Should().NotBeEmpty().And.OnlyContain(s => s.Pan != null);
    }

    [Fact]
    public async Task A_resync_before_the_camera_has_answered_publishes_nothing()
    {
        var host = new FakePluginHostServices();
        var camera = new FakeOnvifCamera { Absolute = true, Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var plugin = await Start(camera, host);
        await WaitUntil(() => camera.Requests.Count > 0, "the camera is being asked");

        await plugin.TriggerResyncAsync(CancellationToken.None);

        host.DeviceEventSink.Discovered.Should().BeEmpty();
        host.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
        camera.Hold.SetResult();
        await WaitUntil(() => Declared(host)?.Pan is not null, "the camera's answer declares it");
        host.DeviceEventSink.Discovered.OfType<DiscoveredCameraDevice>().Should().NotBeEmpty().And.OnlyContain(d => d.Pan != null);
    }

    [Fact]
    public async Task Starting_again_while_running_goes_on_publishing_once_the_camera_has_answered()
    {
        var host = new FakePluginHostServices();
        await using var plugin = await Start(new FakeOnvifCamera { Absolute = true }, host,
            reconcile: TimeSpan.FromMilliseconds(20));
        await WaitUntil(() => States(host).Any(), "the camera is published");

        await plugin.StartAsync(CancellationToken.None);
        var before = States(host).Count();

        await WaitUntil(() => States(host).Skip(before).Any(s => s.Pan is not null), "the running loop asks again");
    }

    [Fact]
    public async Task A_declaration_the_host_refused_is_made_again_on_the_next_tick()
    {
        var host = new TestHost().With<IHttpEgress>(new FakeHttpEgress(new FakeOnvifCamera { Absolute = true }));
        host.Events.RefuseNextDiscoveries = 1;
        await using var plugin = new RtspCameraPlugin(Instance, Config(), host)
        {
            ReconcileInterval = TimeSpan.FromMilliseconds(20),
        };
        await plugin.StartAsync(CancellationToken.None);

        await WaitUntil(() => Declared(host.DeviceEventSink)?.Pan is not null, "the next tick declares it again");
    }

    [Fact]
    public async Task A_camera_that_gains_an_absolute_position_later_gets_its_pad_on_the_next_tick()
    {
        var host = new FakePluginHostServices();
        var camera = new FakeOnvifCamera();
        await using var plugin = await Start(camera, host, reconcile: TimeSpan.FromMilliseconds(20));
        await WaitUntil(() => plugin.GetHealth().Message?.Contains("absolute") == true, "no position at first");

        camera.Overrides["GetNode"] = "Gained-GetNode";
        camera.Overrides["GetStatus"] = "Absolute-GetStatus-Idle";

        await WaitUntil(() => Declared(host)?.Pan is not null, "the camera is asked again, not remembered as without");
        await WaitUntil(() => States(host).Any(s => s.Pan is not null), "and its position is published");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_camera_without_a_position_gets_no_pad_and_health_says_why()
    {
        var host = new FakePluginHostServices();
        var camera = new FakeOnvifCamera();
        await using var plugin = await Start(camera, host);

        await WaitUntil(() => camera.Calls("GetNode").Any(), "the camera is asked what it offers");
        await WaitUntil(() => plugin.GetHealth().Message?.Contains("absolute") == true, "health names the gap");

        host.DeviceEventSink.Discovered.OfType<DiscoveredCameraDevice>().Should().NotBeEmpty().And.OnlyContain(d => d.Pan == null);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        var move = () => plugin.SendDeviceCommandAsync(SourceId, Pan(10), CancellationToken.None);
        await move.Should().ThrowAsync<InvalidOperationException>();
        camera.Calls("AbsoluteMove").Should().BeEmpty();
    }

    [Fact]
    public async Task A_camera_without_an_onvif_address_takes_no_typed_command_and_asks_nothing()
    {
        var host = new FakePluginHostServices();
        var camera = new FakeOnvifCamera();
        await using var plugin = await Start(camera, host, onvif: false);
        await Task.Delay(50);

        Declared(host)!.Pan.Should().BeNull();
        plugin.SupportsTypedCommands.Should().BeFalse();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        camera.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_the_outbound_grant_it_offers_no_pad_and_says_which_grant_is_missing()
    {
        var host = new FakePluginHostServices();
        await using var plugin = await Start(new FakeOnvifCamera { Absolute = true }, host, granted: false);

        Declared(host)!.Pan.Should().BeNull();
        plugin.GetHealth().Should().BeEquivalentTo(new { Status = PluginHealthStatus.Degraded });
        plugin.GetHealth().Message.Should().Contain("http.outbound");

        var move = () => plugin.SendDeviceCommandAsync(SourceId, Pan(10), CancellationToken.None);
        await move.Should().ThrowAsync<InvalidOperationException>().WithMessage("*http.outbound*");
    }

    [Fact]
    public async Task A_pan_command_aims_the_camera_holding_tilt_where_it_is_then_follows_the_move()
    {
        var host = new FakePluginHostServices();
        var camera = new FakeOnvifCamera { Absolute = true };
        await using var plugin = await Start(camera, host);
        await WaitUntil(() => Declared(host)?.Pan is not null, "the pad is declared");
        camera.Statuses.Enqueue("Absolute-GetStatus-Idle");
        camera.Statuses.Enqueue("Absolute-GetStatus-Moving");
        camera.Statuses.Enqueue("Absolute-GetStatus-Idle");

        await plugin.SendDeviceCommandAsync(SourceId, Pan(45), CancellationToken.None);

        var panTilt = camera.Calls("AbsoluteMove").Single().Envelope.Descendants()
            .Single(e => e.Name.LocalName == "PanTilt");
        ((double)panTilt.Attribute("x")!).Should().Be(0.25);
        ((double)panTilt.Attribute("y")!).Should().Be(0.2, "the tilt the camera reported just before the move");
        await WaitUntil(() => States(host).Any(s => s.PtzMoving == true), "the move is reported while it lasts");
    }

    [Fact]
    public async Task Re_aiming_one_axis_mid_move_keeps_the_other_on_its_course()
    {
        var host = new FakePluginHostServices();
        var camera = new FakeOnvifCamera { Absolute = true };
        await using var plugin = await Start(camera, host);
        await WaitUntil(() => Declared(host)?.Pan is not null, "the pad is declared");
        camera.Statuses.Enqueue("Absolute-GetStatus-Moving");

        await plugin.SendDeviceCommandAsync(SourceId, new DeviceCommand(DeviceType.Camera,
            [DeviceCommandValue.Number(PtzAxes.PanKey, 0), DeviceCommandValue.Number(PtzAxes.TiltKey, 0)]),
            CancellationToken.None);
        await plugin.SendDeviceCommandAsync(SourceId, Pan(18), CancellationToken.None);

        var second = camera.Calls("AbsoluteMove").Last().Envelope.Descendants().Single(e => e.Name.LocalName == "PanTilt");
        ((double)second.Attribute("x")!).Should().Be(0.1);
        ((double)second.Attribute("y")!).Should().Be(0, "tilt is still on its way to 0, not at the -0.5 it passes");
    }

    [Fact]
    public async Task A_stopped_plugin_sends_nothing()
    {
        var host = new FakePluginHostServices();
        var camera = new FakeOnvifCamera { Absolute = true };
        var plugin = await Start(camera, host);
        await WaitUntil(() => Declared(host)?.Pan is not null, "the pad is declared");
        await plugin.StopAsync(CancellationToken.None);

        var move = () => plugin.SendDeviceCommandAsync(SourceId, Pan(10), CancellationToken.None);

        await move.Should().ThrowAsync<InvalidOperationException>();
        camera.Calls("AbsoluteMove").Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_move_throws_to_its_sender_and_leaves_health_alone()
    {
        var host = new FakePluginHostServices();
        var camera = new FakeOnvifCamera { Absolute = true };
        await using var plugin = await Start(camera, host);
        await WaitUntil(() => Declared(host)?.Pan is not null, "the pad is declared");
        camera.Overrides["AbsoluteMove"] = "Fault-ActionNotSupported";

        var move = () => plugin.SendDeviceCommandAsync(SourceId, Pan(10), CancellationToken.None);

        await move.Should().ThrowAsync<OnvifException>();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_camera_that_was_down_at_start_gets_its_pad_once_it_answers()
    {
        var host = new FakePluginHostServices();
        var camera = new FakeOnvifCamera { Absolute = true, Unreachable = true };
        await using var plugin = await Start(camera, host, reconcile: TimeSpan.FromMilliseconds(20));
        await WaitUntil(() => plugin.GetHealth().Message?.Contains("did not answer") == true, "health says why");
        await WaitUntil(() => Declared(host) is not null, "a camera that does not answer is still declared");

        camera.Unreachable = false;

        await WaitUntil(() => Declared(host)?.Pan is not null, "the next tick asks again");
        await WaitUntil(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, "and the problem clears");
    }

    [Fact]
    public async Task Refuses_a_command_for_a_camera_it_does_not_own()
    {
        var host = new FakePluginHostServices();
        var camera = new FakeOnvifCamera { Absolute = true };
        await using var plugin = await Start(camera, host);

        var move = () => plugin.SendDeviceCommandAsync("camera-someone-else", Pan(10), CancellationToken.None);

        await move.Should().ThrowAsync<ArgumentException>();
        camera.Calls("AbsoluteMove").Should().BeEmpty();
    }

    [Fact]
    public async Task A_resync_declares_the_pad_again()
    {
        var host = new FakePluginHostServices();
        await using var plugin = await Start(new FakeOnvifCamera { Absolute = true }, host);
        await WaitUntil(() => Declared(host)?.Pan is not null, "the pad is declared");
        var before = host.DeviceEventSink.Discovered.Count;

        await plugin.TriggerResyncAsync(CancellationToken.None);

        host.DeviceEventSink.Discovered.Skip(before).OfType<DiscoveredCameraDevice>()
            .Should().NotBeEmpty().And.OnlyContain(d => d.Pan != null, "a re-declaration replaces the descriptor wholesale");
    }
}
