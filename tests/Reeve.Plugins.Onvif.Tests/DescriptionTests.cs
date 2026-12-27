using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Onvif.Simulator;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class DescriptionTests
{
    [Fact]
    public async Task A_camera_is_declared_with_everything_it_offers()
    {
        await using var rig = await Rig.StartAsync();

        await rig.UntilOnlineAsync(Rig.Relay);

        var camera = rig.Discovered<DiscoveredCameraDevice>(Rig.Camera);
        camera.FriendlyName.Should().Be("Acme Dome 4");
        camera.Motion.Should().NotBeNull();
        camera.Pan!.MinValue.Should().Be(-180);
        camera.Tilt!.MaxValue.Should().Be(90);
        camera.Zoom.Should().NotBeNull();
        camera.PtzPreset!.AllowedValues.Should().Equal("Gate", "Garden");
        camera.AvailableEventTypes.Should().BeEquivalentTo("camera.objectDetected", "raw");
        rig.Discovered<DiscoveredSensorDevice>(Rig.Tamper).TamperDetected.Should().NotBeNull();
        rig.Discovered<DiscoveredSensorDevice>(Rig.Input).ContactOpen.Should().NotBeNull();
        rig.Discovered<DiscoveredSwitchDevice>(Rig.Relay).Channels.Should().ContainSingle();
        var state = rig.States<CameraDevice>(Rig.Camera)[^1];
        (state.Pan, state.Tilt, state.Zoom, state.PtzMoving).Should().Be((45, -45, 50, false));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public async Task The_largest_profile_is_chosen_with_either_media_service(bool media, bool media2, bool listsServices)
    {
        await using var rig = await Rig.StartAsync(c => (c.HasMedia, c.HasMedia2, c.ListsServices) = (media, media2, listsServices));

        await rig.UntilHealthAsync(PluginHealthStatus.Healthy, "profile MainStream (H264 2560x1440). Its profiles: SubStream, MainStream.");
    }

    [Theory]
    [InlineData("prof_sub")]
    [InlineData("substream")]
    public async Task The_operator_chooses_a_profile_by_token_or_name(string wanted)
    {
        await using var rig = await Rig.StartAsync(configure: c => c[OnvifConfig.ProfileKey] = wanted);

        await rig.UntilHealthAsync(PluginHealthStatus.Healthy, "profile SubStream");
    }

    [Fact]
    public async Task A_profile_the_camera_lacks_is_named_with_the_ones_it_has_and_the_rest_works()
    {
        await using var rig = await Rig.StartAsync(configure: c => c[OnvifConfig.ProfileKey] = "4K");

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "no profile named '4K'. Its profiles: SubStream, MainStream.");
        await rig.UntilOnlineAsync();
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera)).Should().BeNull();
    }

    [Fact]
    public async Task H264_is_preferred_over_a_larger_picture_in_another_encoding()
    {
        await using var rig = await Rig.StartAsync(c => c.Profiles.Add(new SimulatedProfile("prof_hevc", "Hevc", "H265", 3840, 2160)));

        await rig.UntilHealthAsync(PluginHealthStatus.Healthy, "profile MainStream");
    }

    [Fact]
    public async Task A_camera_without_events_and_without_pan_and_tilt_is_a_plain_picture()
    {
        await using var rig = await Rig.StartAsync(c =>
        {
            (c.HasEvents, c.HasPtz) = (false, false);
            c.Relays.Clear();
        });

        await rig.UntilOnlineAsync();

        var camera = rig.Discovered<DiscoveredCameraDevice>(Rig.Camera);
        (camera.Motion, camera.Pan, camera.PtzPreset, camera.PtzMoving, camera.AvailableEventTypes).Should().Be((null, null, null, null, null));
        rig.States<CameraDevice>(Rig.Camera)[^1].Motion.Should().BeNull();
        rig.Host.Recorded.Discovered.Should().OnlyContain(d => d.SourceId == Rig.Camera);
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
    }

    [Theory]
    [InlineData("GetNode")]
    [InlineData("GetRelayOutputs")]
    [InlineData("GetDeviceInformation")]
    [InlineData("GetPresets")]
    [InlineData("GetStatus")]
    [InlineData("GetEventProperties")]
    [InlineData("SetSynchronizationPoint")]
    public async Task One_operation_the_camera_refuses_does_not_stop_the_others(string operation)
    {
        await using var rig = await Rig.StartAsync(c => c.Misbehaviours[operation] = Misbehaviour.Refuse);
        await rig.UntilOnlineAsync();

        rig.Simulator.Report("motion", Say.Motion(true));

        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion");
    }

    [Theory]
    [InlineData(Misbehaviour.Refuse)]
    [InlineData(Misbehaviour.BareRefusal)]
    public async Task A_part_the_camera_does_not_have_is_no_fault(Misbehaviour how)
    {
        await using var rig = await Rig.StartAsync(c => c.Misbehaviours["GetRelayOutputs"] = c.Misbehaviours["GetNode"] = how);

        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
        await rig.UntilOnlineAsync();

        rig.Host.Recorded.Discovered.Should().NotContain(d => d.SourceId == Rig.Relay);
        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera).Pan.Should().BeNull();
    }

    [Theory]
    [InlineData(Misbehaviour.Garbage)]
    [InlineData(Misbehaviour.DocumentType)]
    [InlineData(Misbehaviour.Endless)]
    [InlineData(Misbehaviour.Bottomless)]
    [InlineData(Misbehaviour.NoAnswer)]
    [InlineData(Misbehaviour.ServerError)]
    [InlineData(Misbehaviour.RefuseAccess)]
    public async Task A_part_the_camera_fails_to_tell_is_named_and_the_picture_stays(Misbehaviour how)
    {
        await using var rig = await Rig.StartAsync(c => c.Misbehaviours["GetRelayOutputs"] = how,
            timings: Rig.Fast with { Request = TimeSpan.FromMilliseconds(400) });

        await rig.UntilOnlineAsync();

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "did not tell its relay outputs");
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera)).Should().NotBeNull();
    }

    [Fact]
    public async Task What_the_camera_told_before_is_kept_while_it_fails_to_tell_it_again()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync(Rig.Relay);
        rig.Simulator.Change(c => c.Misbehaviours["GetNode"] = Misbehaviour.ServerError);

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "pan, tilt and zoom");
        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera).Pan.Should().NotBeNull();
    }

    [Theory]
    [InlineData(Misbehaviour.Garbage)]
    [InlineData(Misbehaviour.DocumentType)]
    [InlineData(Misbehaviour.NoAnswer)]
    public async Task A_broken_newer_media_service_falls_back_to_the_older_one(Misbehaviour how)
    {
        await using var rig = await Rig.StartAsync(c => c.Misbehaviours["GetServices"] = Misbehaviour.Refuse);
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy, "MainStream");
        await using var broken = await Rig.StartAsync(c => c.Misbehaviours["GetServices"] = how,
            timings: Rig.Fast with { Request = TimeSpan.FromMilliseconds(400) });

        if (how == Misbehaviour.NoAnswer)
        {
            await broken.UntilHealthAsync(PluginHealthStatus.Degraded, "not reachable");
        }
        else
        {
            await broken.UntilHealthAsync(PluginHealthStatus.Healthy, "MainStream");
        }
    }

    [Fact]
    public async Task A_resync_declares_and_publishes_everything_again()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync(Rig.Relay);
        var declared = rig.Host.Recorded.Discovered.Count(d => d.SourceId == Rig.Camera);
        var published = rig.States<CameraDevice>(Rig.Camera).Count;

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await rig.UntilAsync(() => rig.Host.Recorded.Discovered.Count(d => d.SourceId == Rig.Camera) > declared
            && rig.States<CameraDevice>(Rig.Camera).Count > published, "a second declaration");
    }
}
