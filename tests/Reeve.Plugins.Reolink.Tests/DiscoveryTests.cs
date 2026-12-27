using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Plugins.Reolink.Simulator;
using Xunit;

namespace Reeve.Plugins.Reolink.Tests;

public class DiscoveryTests
{
    [Fact]
    public async Task A_camera_is_declared_with_what_it_advertises()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());

        var camera = rig.Discovered<DiscoveredCameraDevice>(Rig.Camera());
        camera.FriendlyName.Should().Be("Driveway");
        camera.Motion.Should().BeEquivalentTo(new DiscoveredToggleFeature("camera.motion", "Motion", false));
        camera.NightVision!.AllowedValues.Should().BeEquivalentTo("auto", "off", "on");
        camera.NightVision.IsControllable.Should().BeTrue();
        camera.NightVisionIllumination!.AllowedValues.Should().BeEquivalentTo("auto", "off");
        camera.Light!.IsControllable.Should().BeTrue();
        camera.LightBrightness.Should().BeEquivalentTo(
            new DiscoveredNumericFeature("camera.lightBrightness", "Floodlight brightness", true, 0, 100, 1, "percent"));
        camera.StatusLight!.IsControllable.Should().BeTrue();
        camera.Zoom!.MinValue.Should().Be(0);
        camera.Zoom.MaxValue.Should().Be(100);
        camera.PtzPreset!.AllowedValues.Should().Equal("Gate", "Garage");
        camera.Pan.Should().BeNull();
        camera.Tilt.Should().BeNull();
    }

    [Fact]
    public async Task A_camera_publishes_the_state_the_device_reports()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());

        var state = rig.State<CameraDevice>(Rig.Camera());
        state.Online.Should().BeTrue();
        state.Motion.Should().BeFalse();
        state.NightVision.Should().Be("auto");
        state.NightVisionIllumination.Should().Be("auto");
        state.Light.Should().BeFalse();
        state.LightBrightness.Should().Be(85);
        state.StatusLight.Should().BeTrue();
        state.Zoom.Should().Be(33);
        state.PtzPreset.Should().BeNull();
    }

    [Fact]
    public async Task A_camera_with_a_siren_gets_a_siren_device()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Siren());

        rig.Discovered<DiscoveredSirenDevice>(Rig.Siren()).FriendlyName.Should().Be("Driveway siren");
        rig.Host.Recorded.CanonicalStateChanges.Should().NotContain(change => change.DeviceSourceId == Rig.Siren(),
            "the device does not report whether its siren sounds");
    }

    [Fact]
    public async Task A_floodlight_and_a_status_light_under_their_other_ability_names_are_declared()
    {
        await using var rig = await Rig.StartAsync(Single(new SimulatedChannel
        {
            Index = 0, Name = "Porch", Model = "RLC-1",
            HasFloodlight = true, FloodlightAbility = "supportFLswitch",
            HasStatusLed = true, StatusLedAbility = "indicatorLight",
        }));
        await rig.UntilOnlineAsync(Rig.Camera());

        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera()).Light.Should().NotBeNull();
        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera()).StatusLight.Should().NotBeNull();
    }

    [Fact]
    public async Task A_battery_camera_is_asked_only_what_does_not_wake_it()
    {
        await using var rig = await Rig.StartAsync(Single(new SimulatedChannel
        {
            Index = 0, Name = "Gate", Model = "Argus", HasBattery = true, HasFloodlight = true, ZoomRange = (0, 33), PtzType = 2,
        }));
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.AfterPollsAsync(20);

        rig.Simulator.Received.Select(r => r.Command).Distinct().Should()
            .NotContain(["GetWhiteLed", "GetZoomFocus", "GetPtzPreset"]);
        rig.Simulator.Received.Count(r => r.Command == "GetIsp").Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_zoom_answer_in_an_unknown_shape_reads_as_no_zoom()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), prepare: s => s.MalformedCommand = "GetZoomFocus");
        await rig.UntilOnlineAsync(Rig.Camera());

        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera()).Zoom.Should().BeNull();
        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera()).Light.Should().NotBeNull();
    }

    private static SimulatedDevice Single(SimulatedChannel channel) =>
        new() { Name = channel.Name, Model = channel.Model, Type = "IPC", Channels = [channel] };

    [Fact]
    public async Task A_doorbell_declares_only_what_it_has()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Doorbell());
        await rig.UntilOnlineAsync(Rig.Camera());

        var camera = rig.Discovered<DiscoveredCameraDevice>(Rig.Camera());
        camera.FriendlyName.Should().Be("Front door");
        camera.Light.Should().BeNull();
        camera.LightBrightness.Should().BeNull();
        camera.Zoom.Should().BeNull();
        camera.PtzPreset.Should().BeNull();
        camera.StatusLight.Should().NotBeNull();
        camera.NightVisionIllumination.Should().NotBeNull();

        var state = rig.State<CameraDevice>(Rig.Camera());
        state.Light.Should().BeNull();
        state.Zoom.Should().BeNull();
    }

    [Fact]
    public async Task A_recorder_declares_one_camera_for_each_connected_channel()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Nvr());
        await rig.UntilOnlineAsync(Rig.Camera(1));

        rig.Host.Recorded.Discovered.Select(d => (d.SourceId, d.FriendlyName)).Distinct().Should().BeEquivalentTo(
        [
            (Rig.Camera(0), "Garden"),
            (Rig.Camera(1), "Yard"),
        ]);
        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera(0)).StatusLight.Should().NotBeNull();
        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera(1)).StatusLight.Should().BeNull();
        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera(1)).Motion.Should().NotBeNull();
    }

    [Fact]
    public async Task A_channel_that_comes_online_later_is_declared_then()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Nvr());
        await rig.UntilOnlineAsync(Rig.Camera(1));

        rig.Simulator.Change(device => device.Channels[2].Online = true);

        await rig.UntilOnlineAsync(Rig.Camera(2));
        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera(2)).FriendlyName.Should().Be("Shed");
    }

    [Fact]
    public async Task A_channel_that_goes_offline_is_reported_unavailable()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Nvr());
        await rig.UntilOnlineAsync(Rig.Camera(1));

        rig.Simulator.Change(device => device.Channels[1].Online = false);

        await rig.UntilAsync(
            () => rig.Host.Recorded.AvailabilityChanges.Last(a => a.DeviceSourceId == Rig.Camera(1)) is { Online: false },
            "channel 1 unavailable");
        rig.Host.Recorded.AvailabilityChanges.Last(a => a.DeviceSourceId == Rig.Camera(0)).Online.Should().BeTrue();
    }

    [Fact]
    public async Task A_renamed_camera_is_declared_again_under_its_new_name()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());

        rig.Simulator.Change(device => device.Channels[0].Name = "Carport");

        await rig.UntilAsync(
            () => rig.Discovered<DiscoveredCameraDevice>(Rig.Camera()).FriendlyName == "Carport", "the new name");
    }

    [Theory]
    [InlineData(null, 0, "/Preview_01_main")]
    [InlineData("sub", 0, "/Preview_01_sub")]
    [InlineData("main", 1, "/Preview_02_main")]
    public async Task The_media_plane_is_told_to_pull_the_channel_over_rtsp(string? stream, int channel, string path)
    {
        var device = SimulatedDevice.Nvr();
        await using var rig = await Rig.StartAsync(device, configure: config =>
        {
            config[ReolinkConfig.RtspPortKey] = "8554";
            if (stream is not null)
            {
                config[ReolinkConfig.StreamKey] = stream;
            }
        });

        var ingest = await rig.Plugin.GetPlaneIngestAsync(Rig.Camera(channel));

        ingest!.Kind.Should().Be(CameraPlaneIngestKind.Pull);
        ingest.Address.Should().Be(new Uri($"rtsp://127.0.0.1:8554{path}"));
        ingest.Username.Should().Be(device.Username);
        ingest.Password.Should().Be(device.Password);
    }

    [Fact]
    public async Task The_media_plane_gets_nothing_for_a_siren_or_a_foreign_device()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());

        (await rig.Plugin.GetPlaneIngestAsync(Rig.Siren())).Should().BeNull();
        (await rig.Plugin.GetPlaneIngestAsync("camera-of-somebody-else")).Should().BeNull();
    }

    [Fact]
    public async Task A_device_that_serves_rtsp_on_another_port_is_reported_degraded()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), configure: c => c[ReolinkConfig.RtspPortKey] = "8554");
        await rig.UntilOnlineAsync(Rig.Camera());

        var health = rig.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Contain("554").And.Contain("8554");
    }

    [Fact]
    public async Task A_device_with_rtsp_off_is_reported_degraded()
    {
        var device = SimulatedDevice.Camera();
        device.RtspEnabled = false;
        await using var rig = await Rig.StartAsync(device);
        await rig.UntilOnlineAsync(Rig.Camera());

        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        rig.Plugin.GetHealth().Message.Should().Contain("RTSP is turned off");
    }
}
