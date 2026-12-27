using System.Globalization;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Plugins.Onvif.Simulator;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class CommandTests
{
    private static async Task<Rig> ReadyAsync(Action<CameraModel>? model = null, OnvifTimings? timings = null)
    {
        var rig = await Rig.StartAsync(model, timings: timings);
        await rig.UntilOnlineAsync(Rig.Relay);
        return rig;
    }

    [Fact]
    public async Task A_position_is_sent_in_the_cameras_own_scale_and_followed_until_it_stops()
    {
        await using var rig = await ReadyAsync();
        rig.Simulator.Change(c => c.PollsWhileMoving = 4);

        await rig.SendAsync(Rig.Camera, DeviceCommandValue.Number("camera.pan", 90), DeviceCommandValue.Number("camera.tilt", 200),
            DeviceCommandValue.Number("camera.zoom", 25));

        rig.Simulator.Read(c => (c.Pan, c.Tilt, c.Zoom)).Should().Be((0.5, 1, 0.25));
        rig.Simulator.Count("AbsoluteMove").Should().Be(1);
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.PtzMoving is true, "a moving camera");
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera,
            s => (s.Pan, s.Tilt, s.Zoom, s.PtzMoving) == (90, 90, 25, false), "a camera at rest at its target");
    }

    [Fact]
    public async Task One_axis_holds_the_other_where_the_camera_points()
    {
        await using var rig = await ReadyAsync();

        await rig.SendAsync(Rig.Camera, DeviceCommandValue.Number("camera.pan", -90));

        rig.Simulator.Read(c => (c.Pan, c.Tilt)).Should().Be((-0.5, -0.5));
    }

    [Fact]
    public async Task Zoom_alone_leaves_pan_and_tilt_out_of_the_request()
    {
        await using var rig = await ReadyAsync();

        await rig.SendAsync(Rig.Camera, DeviceCommandValue.Number("camera.zoom", 100));

        rig.Simulator.Received.Last(c => c.Operation == "AbsoluteMove").Body.Should().NotContain("PanTilt");
        rig.Simulator.Read(c => c.Zoom).Should().Be(1);
    }

    [Theory]
    [InlineData("camera.ptzPreset", "Attic")]
    [InlineData("camera.nightVision", "on")]
    public async Task A_command_with_a_part_the_camera_cannot_do_is_refused_whole(string key, string value)
    {
        await using var rig = await ReadyAsync();

        var send = () => rig.SendAsync(Rig.Camera, DeviceCommandValue.Number("camera.pan", 10), DeviceCommandValue.OpenEnum(key, value));

        await send.Should().ThrowAsync<Exception>();
        (rig.Simulator.Count("AbsoluteMove") + rig.Simulator.Count("GotoPreset")).Should().Be(0);
    }

    [Fact]
    public async Task A_preset_together_with_a_position_is_refused()
    {
        await using var rig = await ReadyAsync();

        var send = () => rig.SendAsync(Rig.Camera, DeviceCommandValue.Number("camera.zoom", 10), DeviceCommandValue.OpenEnum("camera.ptzPreset", "Gate"));

        await send.Should().ThrowAsync<ArgumentException>();
        (rig.Simulator.Count("AbsoluteMove") + rig.Simulator.Count("GotoPreset")).Should().Be(0);
    }

    [Fact]
    public async Task A_camera_that_moves_only_relatively_offers_its_presets_and_no_position()
    {
        await using var rig = await ReadyAsync(c => c.HasAbsolutePosition = false);

        var camera = rig.Discovered<DiscoveredCameraDevice>(Rig.Camera);
        (camera.Pan, camera.Zoom, camera.PtzMoving).Should().Be((null, null, null));
        await rig.SendAsync(Rig.Camera, DeviceCommandValue.OpenEnum("camera.ptzPreset", "Garden"));

        rig.Simulator.Received.Last(c => c.Operation == "GotoPreset").Body.Should().Contain(">2<");
    }

    [Fact]
    public async Task Presets_with_the_same_name_stay_apart()
    {
        await using var rig = await ReadyAsync(c => c.Presets.Add(("7", "Gate")));

        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera).PtzPreset!.AllowedValues.Should().Equal("Gate", "Garden", "Gate (7)");
        await rig.SendAsync(Rig.Camera, DeviceCommandValue.OpenEnum("camera.ptzPreset", "Gate (7)"));

        rig.Simulator.Received.Last(c => c.Operation == "GotoPreset").Body.Should().Contain(">7<");
    }

    [Fact]
    public async Task A_relay_has_no_state_until_one_is_known_and_then_the_one_that_was_set()
    {
        await using var rig = await ReadyAsync();
        rig.States<SwitchDevice>(Rig.Relay).Should().BeEmpty();

        await rig.SendAsync(Rig.Relay, DeviceCommandValue.Toggle("switch.channels[0].isOn", true));

        rig.Simulator.Read(c => c.RelayStates["relay_0"]).Should().BeTrue();
        await rig.UntilStateAsync<SwitchDevice>(Rig.Relay, s => s.Channels[0].IsOn, "a closed relay");
    }

    [Fact]
    public async Task A_relay_the_camera_reports_follows_the_camera()
    {
        await using var rig = await ReadyAsync(c => c.States["relay"] = Say.Relay(false));
        await rig.UntilStateAsync<SwitchDevice>(Rig.Relay, s => !s.Channels[0].IsOn, "an idle relay");

        rig.Simulator.Report("relay", Say.Relay(true));

        await rig.UntilStateAsync<SwitchDevice>(Rig.Relay, s => s.Channels[0].IsOn, "a relay somebody else switched");
    }

    [Fact]
    public async Task A_relay_that_returns_by_itself_reads_off_after_its_delay()
    {
        await using var rig = await ReadyAsync(c => c.Relays[0] = new SimulatedRelay("relay_0", true, "PT0.3S"));

        await rig.SendAsync(Rig.Relay, DeviceCommandValue.Toggle("switch.channels[0].isOn", true));

        await rig.UntilAsync(() => rig.States<SwitchDevice>(Rig.Relay).Select(s => s.Channels[0].IsOn).SequenceEqual([true, false]),
            "on, then off");
        rig.Simulator.Count("SetRelayOutputState").Should().Be(1);
    }

    [Fact]
    public async Task A_command_the_camera_refuses_says_so()
    {
        await using var rig = await ReadyAsync(c => c.Misbehaviours["SetRelayOutputState"] = Misbehaviour.Refuse);

        var send = () => rig.SendAsync(Rig.Relay, DeviceCommandValue.Toggle("switch.channels[0].isOn", true));

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("ActionNotSupported");
        rig.States<SwitchDevice>(Rig.Relay).Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_without_an_answer_may_have_been_executed_and_is_sent_once()
    {
        await using var rig = await ReadyAsync(c => c.Misbehaviours["SetRelayOutputState"] = Misbehaviour.NoAnswer,
            Rig.Fast with { Request = TimeSpan.FromMilliseconds(400) });

        var send = () => rig.SendAsync(Rig.Relay, DeviceCommandValue.Toggle("switch.channels[0].isOn", true));

        (await send.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain("may have been executed");
        rig.Simulator.Count("SetRelayOutputState").Should().Be(1);
    }

    [Fact]
    public async Task A_command_to_an_unreachable_camera_is_not_sent()
    {
        await using var rig = await ReadyAsync();
        rig.Simulator.GoDown();
        await rig.UntilOnlineAsync(online: false);

        var send = () => rig.SendAsync(Rig.Camera, DeviceCommandValue.Number("camera.zoom", 10));

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("nothing was sent");
        rig.Simulator.Count("AbsoluteMove").Should().Be(0);
    }

    [Fact]
    public async Task The_restart_action_restarts_the_camera_only_when_confirmed()
    {
        await using var rig = await ReadyAsync();
        var flow = ((IInstanceActionFlowProvider)rig.Plugin).InstanceActionFlows.Single(f => f.ActionId == "restart-camera");
        flow.StartStep.Mode.Should().Be(ConfigFlowStepMode.InfoMessage);
        rig.Simulator.Read(c => c.Restarts).Should().Be(0);

        var result = await flow.SubmitAsync(flow.StartStep.Id, new Dictionary<string, object?>(), null!, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        rig.Simulator.Read(c => c.Restarts).Should().Be(1);
    }

    [Fact]
    public async Task Numbers_travel_with_a_dot_in_any_culture()
    {
        var before = CultureInfo.DefaultThreadCurrentCulture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("pl-PL");
        try
        {
            await using var rig = await ReadyAsync();
            await rig.SendAsync(Rig.Camera, DeviceCommandValue.Number("camera.zoom", 12.5));
            rig.Simulator.Read(c => c.Zoom).Should().Be(0.125);
        }
        finally
        {
            CultureInfo.DefaultThreadCurrentCulture = before;
        }
    }
}
