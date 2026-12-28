using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Onvif.Simulator;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class EventTests
{
    [Fact]
    public async Task Motion_is_published_as_state_and_repeated_as_a_heartbeat_until_it_ends()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is false, "no motion");

        rig.Simulator.Report("motion", Say.Motion(true));

        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion");
        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraMotionDetected).Count >= 3, "three heartbeats");

        rig.Simulator.Report("motion", Say.Motion(false));

        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is false, "the end of motion");
    }

    [Fact]
    public async Task A_camera_that_never_said_whether_it_sees_motion_is_unknown_not_still()
    {
        await using var rig = await Rig.StartAsync(c => c.RepeatsStates = false);

        await rig.UntilOnlineAsync();
        await rig.UntilOnlineAsync(Rig.Tamper);

        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera).Motion.Should().NotBeNull();
        rig.States<CameraDevice>(Rig.Camera).Should().NotBeEmpty().And.OnlyContain(s => s.Motion == null);
        rig.States<SensorDevice>(Rig.Tamper).Should().NotBeEmpty().And.OnlyContain(s => s.TamperDetected == null);

        rig.Simulator.Report("motion", Say.Motion(false));
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is false, "a camera that said so");
    }

    [Fact]
    public async Task The_first_state_waits_for_what_the_camera_repeats_so_a_takeover_never_erases_a_known_one()
    {
        await using var rig = await Rig.StartAsync(c => c.States["motion"] = Say.Motion(true));

        await rig.UntilOnlineAsync();
        await rig.UntilOnlineAsync(Rig.Tamper);

        rig.States<CameraDevice>(Rig.Camera)[0].Motion.Should().BeTrue();
        rig.States<SensorDevice>(Rig.Tamper)[0].TamperDetected.Should().BeFalse();
    }

    [Fact]
    public async Task Motion_is_unknown_while_the_camera_restarts_and_known_again_after()
    {
        await using var rig = await Rig.StartAsync(c => c.States["motion"] = Say.Motion(true));
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion");

        rig.Simulator.GoDown();

        await rig.UntilOnlineAsync(online: false);
        rig.States<CameraDevice>(Rig.Camera)[^1].Motion.Should().BeNull();
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "not reachable");
        await rig.UntilOnlineAsync(Rig.Tamper, online: false);
        await rig.UntilOnlineAsync(Rig.Relay, online: false);

        rig.Simulator.Change(c => c.States["motion"] = Say.Motion(false));
        rig.Simulator.ComeBack();

        await rig.UntilOnlineAsync();
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is false, "the state after the restart");
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
        rig.States<CameraDevice>(Rig.Camera).Select(s => s.Motion).Where(m => m is not null).Should().Equal(true, false);
    }

    [Fact]
    public async Task A_subscription_the_camera_dropped_is_replaced_and_the_state_is_unknown_in_between()
    {
        await using var rig = await Rig.StartAsync(c => c.States["motion"] = Say.Motion(true));
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion");
        rig.Simulator.Change(c => c.Misbehaviours["CreatePullPointSubscription"] = Misbehaviour.Refuse);

        rig.Simulator.Restart();

        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is null, "unknown motion");
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "reports no events");
        rig.Availability(Rig.Camera).Should().BeTrue();

        rig.Simulator.Change(c => c.Misbehaviours.Clear());
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion again");
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_subscription_is_renewed_before_it_ends()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync();

        for (var renewals = 1; renewals <= 3; renewals++)
        {
            rig.Simulator.Pass(TimeSpan.FromSeconds(70));
            rig.Simulator.Report("motion", Say.Motion(renewals % 2 == 0));
            await rig.UntilCalledAsync("Renew", renewals);
            await rig.UntilCalledAsync("PullMessages", rig.Simulator.Count("PullMessages") + 1);
        }

        rig.Simulator.CreatedSubscriptions.Should().Be(1);
    }

    [Fact]
    public async Task A_subscription_the_camera_extends_itself_is_not_renewed()
    {
        await using var rig = await Rig.StartAsync(c => c.ExtendsOnPull = true);
        await rig.UntilOnlineAsync();

        for (var pass = 0; pass < 3; pass++)
        {
            var pulls = rig.Simulator.Count("PullMessages");
            rig.Simulator.Pass(TimeSpan.FromSeconds(50));
            rig.Simulator.Report("motion", Say.Motion(pass % 2 == 0));
            await rig.UntilCalledAsync("PullMessages", pulls + 2);
        }

        rig.Simulator.Count("Renew").Should().Be(0);
        rig.Simulator.CreatedSubscriptions.Should().Be(1);
    }

    [Fact]
    public async Task An_expired_subscription_is_replaced()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync();

        rig.Simulator.Pass(TimeSpan.FromMinutes(10));

        await rig.UntilSubscribedAsync(2);
        rig.Simulator.Report("motion", Say.Motion(true));
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion on the new subscription");
    }

    [Fact]
    public async Task Stopping_releases_the_subscription()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync();

        await rig.Plugin.StopAsync(CancellationToken.None);

        rig.Simulator.LiveSubscriptions.Should().Be(0);
        rig.Availability(Rig.Camera).Should().BeTrue("stopping is not an outage");
    }

    [Fact]
    public async Task A_subscription_addressed_by_reference_parameters_works()
    {
        await using var rig = await Rig.StartAsync(c => c.UsesReferenceParameters = true);
        await rig.UntilOnlineAsync();

        rig.Simulator.Report("motion", Say.Motion(true));

        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion");
    }

    [Theory]
    [InlineData("CreatePullPointSubscription", Misbehaviour.Garbage)]
    [InlineData("CreatePullPointSubscription", Misbehaviour.RefuseAccess)]
    [InlineData("PullMessages", Misbehaviour.DocumentType)]
    [InlineData("PullMessages", Misbehaviour.Endless)]
    [InlineData("PullMessages", Misbehaviour.Bottomless)]
    [InlineData("PullMessages", Misbehaviour.NoAnswer)]
    public async Task Events_that_fail_leave_the_picture_and_the_controls(string operation, Misbehaviour how)
    {
        await using var rig = await Rig.StartAsync(c => c.Misbehaviours[operation] = how,
            timings: Rig.Fast with { Request = TimeSpan.FromMilliseconds(300) });

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "reports no events");
        await rig.UntilOnlineAsync();

        await rig.SendAsync(Rig.Camera, DeviceCommandValue.OpenEnum("camera.ptzPreset", "Gate"));
        rig.States<CameraDevice>(Rig.Camera).Should().OnlyContain(s => s.Motion == null);
    }

    [Fact]
    public async Task A_detection_is_reported_once_when_it_starts_and_not_when_the_camera_repeats_it()
    {
        await using var rig = await Rig.StartAsync(c => c.States["person"] = Say.Person(true));
        await rig.UntilOnlineAsync();
        rig.Simulator.Signal(Say.Person(true));
        rig.Simulator.Signal(Say.Person(false));
        rig.Simulator.Signal(Say.Person(true));
        rig.Simulator.Signal(Say.Crossing("Driveway", 1));
        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.Raw).Count == 1, "the crossing after the detections");

        var detected = rig.Events(DeviceEventTypeTokens.CameraObjectDetected).Should().ContainSingle().Subject;
        detected.Payload.ObjectClass.Should().Be("person");
    }

    [Fact]
    public async Task Every_line_crossing_is_reported_with_the_name_of_its_rule()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync();

        rig.Simulator.Signal(Say.Crossing("Driveway", 1));
        rig.Simulator.Signal(Say.Crossing("Driveway", 2));

        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.Raw).Count == 2, "two crossings");
        rig.Events(DeviceEventTypeTokens.Raw).Should().OnlyContain(e => e.Payload.Raw == "lineCrossed" && e.Payload.Zone == "Driveway");
    }

    [Fact]
    public async Task Tamper_and_a_digital_input_are_devices_of_their_own()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilStateAsync<SensorDevice>(Rig.Input, s => s.ContactOpen is false, "an idle input");

        rig.Simulator.Report("tamper", Say.Tamper(true));
        rig.Simulator.Report("input", Say.Input(true));

        await rig.UntilStateAsync<SensorDevice>(Rig.Tamper, s => s.TamperDetected is true, "tamper");
        await rig.UntilStateAsync<SensorDevice>(Rig.Input, s => s.ContactOpen is true, "an active input");
    }

    [Fact]
    public async Task Motion_of_another_video_source_of_the_same_device_is_not_this_cameras()
    {
        await using var rig = await Rig.StartAsync(c =>
        {
            c.States.Remove("motion");
            c.Profiles.Add(new SimulatedProfile("prof_other", "Other", "H264", 640, 360, "vs1"));
        });
        await rig.UntilOnlineAsync();

        rig.Simulator.Signal(Say.Motion(true, "vs1"));
        rig.Simulator.Signal(Say.Motion(false));

        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is false, "this camera's motion");
        rig.States<CameraDevice>(Rig.Camera).Should().NotContain(s => s.Motion == true);
    }

    [Fact]
    public async Task A_camera_that_does_not_list_its_topics_gets_motion_once_it_reports_some()
    {
        await using var rig = await Rig.StartAsync(c => (c.ListsTopics, c.RepeatsStates) = (false, false));
        await rig.UntilOnlineAsync();
        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera).Motion.Should().BeNull();

        rig.Simulator.Report("motion", Say.Motion(true));

        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion");
        rig.Discovered<DiscoveredCameraDevice>(Rig.Camera).Motion.Should().NotBeNull();
    }

    [Fact]
    public async Task A_state_the_camera_deletes_is_unknown()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is false, "no motion");

        rig.Simulator.Signal(Say.Motion(false), "Deleted");

        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is null, "unknown motion");
    }
}
