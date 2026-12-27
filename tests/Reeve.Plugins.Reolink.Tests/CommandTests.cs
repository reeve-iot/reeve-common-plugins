using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Reolink.Simulator;
using Xunit;

namespace Reeve.Plugins.Reolink.Tests;

public class CommandTests
{
    private static async Task<Rig> ReadyCameraAsync()
    {
        var rig = await Rig.StartAsync(SimulatedDevice.Camera(), describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera());
        return rig;
    }

    [Fact]
    public async Task The_floodlight_turns_on_and_keeps_its_brightness()
    {
        await using var rig = await ReadyCameraAsync();

        await rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));

        rig.Simulator.Read(d => (d.Channels[0].FloodlightState, d.Channels[0].FloodlightBrightness)).Should().Be((1, 85));
        rig.State<CameraDevice>(Rig.Camera()).Light.Should().BeTrue();
        rig.State<CameraDevice>(Rig.Camera()).LightBrightness.Should().Be(85);
    }

    [Fact]
    public async Task The_floodlight_and_its_brightness_are_set_in_one_request()
    {
        await using var rig = await ReadyCameraAsync();

        await rig.SendAsync(Rig.Camera(), DeviceType.Camera,
            DeviceCommandValue.Toggle("camera.light", true), DeviceCommandValue.Number("camera.lightBrightness", 40));

        rig.Simulator.Read(d => (d.Channels[0].FloodlightState, d.Channels[0].FloodlightBrightness)).Should().Be((1, 40));
        rig.Simulator.Received.Count(r => r.Command == "SetWhiteLed").Should().Be(1);
        rig.State<CameraDevice>(Rig.Camera()).LightBrightness.Should().Be(40);
    }

    [Theory]
    [InlineData("on", "Black&White")]
    [InlineData("off", "Color")]
    [InlineData("auto", "Auto")]
    public async Task Night_vision_is_set_and_leaves_the_other_picture_settings_alone(string token, string vendor)
    {
        await using var rig = await ReadyCameraAsync();
        rig.Simulator.Change(d => d.Channels[0].DayNight = token == "auto" ? "Color" : "Auto");
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).NightVision != "auto" || token != "auto", "the changed mode");

        await rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Enum("camera.nightVision", token));

        rig.Simulator.Read(d => d.Channels[0].DayNight).Should().Be(vendor);
        rig.State<CameraDevice>(Rig.Camera()).NightVision.Should().Be(token);
    }

    [Fact]
    public async Task Night_vision_keeps_a_picture_setting_changed_on_the_device_since_the_last_reading()
    {
        await using var rig = await ReadyCameraAsync();
        rig.Simulator.Change(d => d.Channels[0].AntiFlicker = "50HZ");

        await rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Enum("camera.nightVision", "on"));

        rig.Simulator.Read(d => (d.Channels[0].DayNight, d.Channels[0].AntiFlicker)).Should().Be(("Black&White", "50HZ"));
    }

    [Fact]
    public async Task A_command_refused_in_part_publishes_what_the_device_has_now()
    {
        await using var rig = await ReadyCameraAsync();
        rig.Simulator.Change(d => d.Channels[0].Presets.RemoveAll(p => p.Name == "Garage"));

        var send = () => rig.SendAsync(Rig.Camera(), DeviceType.Camera,
            DeviceCommandValue.Toggle("camera.statusLight", false), DeviceCommandValue.OpenEnum("camera.ptzPreset", "Garage"));

        await send.Should().ThrowAsync<InvalidOperationException>();
        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).StatusLight is false, "the status light the device switched off");
    }

    [Fact]
    public async Task A_command_the_device_does_not_answer_is_reported_as_possibly_executed()
    {
        var host = new TestHost();
        host.Egress.Timeout = TimeSpan.FromSeconds(1);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), host, describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera());
        rig.Simulator.BeforeChange = () => released.Task;

        try
        {
            var send = () => rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));

            (await send.Should().ThrowAsync<TimeoutException>()).WithMessage("*may have been executed*");
        }
        finally
        {
            released.SetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_siren_command_whose_answer_is_lost_may_have_run_and_its_old_state_is_not_published_again(bool gateway)
    {
        await using var rig = await ReadyCameraAsync();
        await rig.SendAsync(Rig.Siren(), DeviceType.Siren, DeviceCommandValue.Toggle("siren.isOn", false));
        rig.Simulator.AnswersThroughABrokenGateway = gateway;
        rig.Simulator.LosesTheAnswerTo = "AudioAlarmPlay";
        var readings = rig.Simulator.Received.Count(r => r.Command == "GetAbility");
        var published = rig.Host.Recorded.CanonicalStateChanges.Count(change => change.DeviceSourceId == Rig.Siren());

        var send = () => rig.SendAsync(Rig.Siren(), DeviceType.Siren, DeviceCommandValue.Toggle("siren.isOn", true));

        (await send.Should().ThrowAsync<TimeoutException>()).WithMessage("*may have been executed*");
        rig.Simulator.Read(d => d.Channels[0].SirenSounding).Should().BeTrue();
        await rig.UntilAsync(() => rig.Simulator.Received.Count(r => r.Command == "GetAbility") > readings, "the device read again");
        await rig.AfterPollsAsync(1);
        rig.Host.Recorded.CanonicalStateChanges.Count(change => change.DeviceSourceId == Rig.Siren()).Should().Be(published);
    }

    [Fact]
    public async Task A_command_whose_answer_is_lost_makes_the_plugin_read_what_the_device_did()
    {
        await using var rig = await ReadyCameraAsync();
        rig.Simulator.LosesTheAnswerTo = "SetWhiteLed";

        var send = () => rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));

        await send.Should().ThrowAsync<TimeoutException>();
        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).Light is true, "the light the device switched on");
    }

    [Fact]
    public async Task A_command_whose_session_is_lost_halfway_says_how_much_was_carried_out()
    {
        await using var rig = await ReadyCameraAsync();
        rig.Simulator.BeforeChange = () =>
        {
            rig.Simulator.LosesTheSessionAfter = 1;
            return Task.CompletedTask;
        };

        var send = () => rig.SendAsync(Rig.Camera(), DeviceType.Camera,
            DeviceCommandValue.Enum("camera.nightVisionIllumination", "off"), DeviceCommandValue.Toggle("camera.statusLight", false));

        (await send.Should().ThrowAsync<TimeoutException>()).WithMessage("*1 of 2 parts*");
        rig.Simulator.LosesTheSessionAfter = null;
        rig.Simulator.Read(d => (d.Channels[0].InfraredState, d.Channels[0].StatusLed)).Should().Be(("Off", "On"));
        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).NightVisionIllumination == "off", "what the device did");
    }

    [Fact]
    public async Task A_command_after_the_device_forgot_the_session_logs_in_and_runs()
    {
        await using var rig = await ReadyCameraAsync();
        rig.Simulator.ExpireSessions();

        await rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));

        rig.Simulator.Read(d => d.Channels[0].FloodlightState).Should().Be(1);
    }

    [Fact]
    public async Task A_command_waiting_while_the_plugin_stops_is_refused_and_leaves_no_session_behind()
    {
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await ReadyCameraAsync();
        rig.Simulator.BeforeChange = () =>
        {
            reached.TrySetResult();
            return released.Task;
        };
        var running = rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));
        await reached.Task;
        var waiting = rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.statusLight", false));

        var stopping = rig.Plugin.StopAsync(CancellationToken.None);
        released.SetResult();
        await stopping;
        await running;

        (await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<InvalidOperationException>()).WithMessage("*not running*");
        (rig.Simulator.LoginCount, rig.Simulator.LogoutCount).Should().Be((1, 1));
        rig.Simulator.Read(d => d.Channels[0].StatusLed).Should().Be("On");
    }

    [Theory]
    [InlineData("off", "Off")]
    [InlineData("auto", "Auto")]
    public async Task The_infrared_lights_are_switched(string token, string vendor)
    {
        await using var rig = await ReadyCameraAsync();

        await rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Enum("camera.nightVisionIllumination", token));

        rig.Simulator.Read(d => d.Channels[0].InfraredState).Should().Be(vendor);
        rig.State<CameraDevice>(Rig.Camera()).NightVisionIllumination.Should().Be(token);
    }

    [Fact]
    public async Task The_status_light_is_switched_off()
    {
        await using var rig = await ReadyCameraAsync();

        await rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.statusLight", false));

        rig.Simulator.Read(d => d.Channels[0].StatusLed).Should().Be("Off");
        rig.State<CameraDevice>(Rig.Camera()).StatusLight.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(50, 17)]
    [InlineData(100, 33)]
    [InlineData(250, 33)]
    public async Task Zoom_in_percent_becomes_a_position_in_the_range_of_the_lens(double percent, int position)
    {
        await using var rig = await ReadyCameraAsync();

        await rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Number("camera.zoom", percent));

        rig.Simulator.Read(d => d.Channels[0].ZoomPosition).Should().Be(position);
        rig.State<CameraDevice>(Rig.Camera()).Zoom.Should().Be((int)Math.Round(position * 100.0 / 33, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public async Task A_preset_is_called_by_its_name()
    {
        await using var rig = await ReadyCameraAsync();

        await rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.OpenEnum("camera.ptzPreset", "Garage"));

        rig.Simulator.Read(d => d.Channels[0].LastPresetId).Should().Be(1);
    }

    [Fact]
    public async Task An_unknown_preset_is_refused_before_anything_is_sent()
    {
        await using var rig = await ReadyCameraAsync();

        var send = () => rig.SendAsync(Rig.Camera(), DeviceType.Camera,
            DeviceCommandValue.Toggle("camera.light", true), DeviceCommandValue.OpenEnum("camera.ptzPreset", "Roof"));

        (await send.Should().ThrowAsync<ArgumentException>()).WithMessage("*Roof*");
        rig.Simulator.Read(d => d.Channels[0].FloodlightState).Should().Be(0);
    }

    [Fact]
    public async Task A_capability_the_camera_lacks_is_refused()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Doorbell());
        await rig.UntilOnlineAsync(Rig.Camera());

        var send = () => rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));

        (await send.Should().ThrowAsync<NotSupportedException>()).WithMessage("*camera.light*");
    }

    [Fact]
    public async Task Pan_is_refused_because_the_device_has_no_absolute_position()
    {
        await using var rig = await ReadyCameraAsync();

        var send = () => rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Number("camera.pan", 10));

        await send.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task The_siren_sounds_until_it_is_switched_off()
    {
        await using var rig = await ReadyCameraAsync();

        await rig.SendAsync(Rig.Siren(), DeviceType.Siren, DeviceCommandValue.Toggle("siren.isOn", true));

        rig.Simulator.Read(d => d.Channels[0].SirenSounding).Should().BeTrue();
        rig.State<SirenDevice>(Rig.Siren()).IsOn.Should().BeTrue();

        await rig.SendAsync(Rig.Siren(), DeviceType.Siren, DeviceCommandValue.Toggle("siren.isOn", false));

        rig.Simulator.Read(d => d.Channels[0].SirenSounding).Should().BeFalse();
        rig.State<SirenDevice>(Rig.Siren()).IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task A_command_for_a_channel_of_a_recorder_reaches_that_channel()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Nvr(), describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera(1));

        await rig.SendAsync(Rig.Camera(1), DeviceType.Camera, DeviceCommandValue.Enum("camera.nightVisionIllumination", "off"));

        rig.Simulator.Read(d => (d.Channels[0].InfraredState, d.Channels[1].InfraredState)).Should().Be(("Auto", "Off"));
    }

    [Fact]
    public async Task A_command_the_device_refuses_fails_and_changes_no_published_state()
    {
        await using var rig = await ReadyCameraAsync();
        rig.Simulator.Change(d => d.Channels[0].Presets.RemoveAll(p => p.Name == "Garage"));

        var send = () => rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.OpenEnum("camera.ptzPreset", "Garage"));

        (await send.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*PtzCtrl*-4*");
    }

    [Fact]
    public async Task A_command_for_a_device_of_another_plugin_is_refused()
    {
        await using var rig = await ReadyCameraAsync();

        var send = () => rig.SendAsync("camera-of-somebody-else", DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));

        await send.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_command_by_name_is_refused()
    {
        await using var rig = await ReadyCameraAsync();

        var send = () => rig.Plugin.SendDeviceCommandAsync(Rig.Camera(), "light", "{}", CancellationToken.None);

        await send.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_replica_without_the_device_hands_the_command_to_the_holder()
    {
        var ownership = new FakeOwnership { Grant = false };
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));
        await rig.UntilFollowingAsync();

        await rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));

        ownership.Forwarded.Should().ContainSingle().Which.DeviceSourceId.Should().Be(Rig.Camera());
        rig.Simulator.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_no_holder_ran_fails_as_safe_to_send_again()
    {
        var ownership = new FakeOwnership
        {
            Grant = false,
            ForwardFailure = new PluginHolderUnavailableException("reolink", PluginHolderUnavailableReason.NoHolder),
        };
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));
        await rig.UntilFollowingAsync();

        var send = () => rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));

        (await send.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*safe to send it again*");
    }
}
