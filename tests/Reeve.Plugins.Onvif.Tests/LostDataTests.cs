using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Onvif.Events;
using Reeve.Plugins.Onvif.Simulator;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class LostDataTests
{
    private static void FailToDescribe(CameraModel camera) =>
        camera.Misbehaviours["GetServices"] = camera.Misbehaviours["GetCapabilities"] = Misbehaviour.ServerError;

    [Fact]
    public async Task A_camera_that_is_dead_from_the_start_reads_offline_with_unknown_motion_without_any_memory()
    {
        await using var rig = await Rig.StartAsync(FailToDescribe);

        await rig.UntilOnlineAsync(online: false);

        var state = rig.States<CameraDevice>(Rig.Camera).Should().ContainSingle().Subject;
        (state.Online, state.Motion).Should().Be((false, null));
    }

    [Fact]
    public async Task Motion_whose_end_was_lost_ends_when_the_camera_is_asked_again()
    {
        await using var rig = await Rig.StartAsync(timings: Rig.Fast with { Confirm = TimeSpan.FromMilliseconds(100) });
        await rig.UntilOnlineAsync();
        rig.Simulator.Report("motion", Say.Motion(true));
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion");

        rig.Simulator.RememberSilently("motion", Say.Motion(false));

        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is false, "the end the camera had not sent");
        rig.Simulator.CreatedSubscriptions.Should().Be(1);
    }

    [Fact]
    public async Task Motion_a_camera_never_confirms_becomes_unknown_and_an_open_input_stays()
    {
        await using var rig = await Rig.StartAsync(c => c.RepeatsStates = false, timings: Rig.Fast with
        {
            Confirm = TimeSpan.FromMilliseconds(100), LongestUnconfirmed = TimeSpan.FromMilliseconds(400),
        });
        await rig.UntilOnlineAsync();
        rig.Simulator.Report("input", Say.Input(true));
        rig.Simulator.Report("motion", Say.Motion(true));
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion");

        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is null, "unknown motion");

        rig.States<SensorDevice>(Rig.Input)[^1].ContactOpen.Should().BeTrue();
        rig.Simulator.Report("motion", Say.Motion(true));
        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "the next motion");
    }

    [Fact]
    public async Task A_ring_arrives_while_the_camera_fails_to_tell_its_settings()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync();
        await rig.UntilCalledAsync("PullMessages", rig.Simulator.Count("PullMessages") + 1);
        rig.Simulator.Change(FailToDescribe);
        var asked = rig.Simulator.Count("GetServices");
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.UntilCalledAsync("GetServices", asked + 3);

        rig.Simulator.Signal(Say.Ring(true));

        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the ring");
        rig.Host.Recorded.AvailabilityChanges.Should().OnlyContain(a => a.Online);
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "fails to tell its settings");
        rig.Simulator.Change(c => c.Misbehaviours.Clear());
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
        rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Should().ContainSingle();
    }

    [Fact]
    public async Task A_ring_that_could_not_be_delivered_in_time_is_logged_and_not_rung_late()
    {
        await using var rig = await Rig.StartAsync(timings: Rig.Fast with
        {
            RefusedSignIn = TimeSpan.FromMilliseconds(600), OldestEvent = TimeSpan.FromMilliseconds(100),
        });
        await rig.UntilOnlineAsync();
        rig.Simulator.Change(c => c.Misbehaviours["GetServices"] = Misbehaviour.RefuseAccess);
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.UntilOnlineAsync(online: false);
        var pulls = rig.Simulator.Count("PullMessages");
        rig.Simulator.Signal(Say.Ring(true));
        await rig.UntilCalledAsync("PullMessages", pulls + 1);

        rig.Simulator.Change(c => c.Misbehaviours.Clear());
        await rig.UntilOnlineAsync();

        await rig.UntilAsync(() => rig.Host.LogLines.Any(line => line.Contains("camera.doorbellPressed") && line.Contains("dropped")), "the log line");
        rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Should().BeEmpty();
    }

    [Fact]
    public async Task The_chosen_profile_is_the_same_after_a_restart_even_when_a_larger_one_appeared()
    {
        var storage = TestHost.NewStorage();
        await using (var first = await Rig.StartAsync(host: new TestHost().WithStorage(storage)))
        {
            await first.UntilHealthAsync(PluginHealthStatus.Healthy, "profile MainStream");
        }

        static void Grow(CameraModel camera) => camera.Profiles.Insert(0, new SimulatedProfile("a", "Large", "H264", 3840, 2160));
        await using var second = await Rig.StartAsync(Grow, host: new TestHost().WithStorage(storage));
        await second.UntilHealthAsync(PluginHealthStatus.Healthy, "profile MainStream");
        await using var follower = await Rig.StartAsync(Grow, host: new TestHost().WithStorage(storage)
            .With<IPluginConnectionOwnership>(new FakeOwnership { Grant = false }));
        (await follower.Plugin.GetPlaneIngestAsync(Rig.Camera))!.Address!.AbsolutePath.Should().Be("/live/prof_main");
    }

    [Theory]
    [InlineData(SignInMode.HttpDigest)]
    [InlineData(SignInMode.MessageDigest)]
    public async Task An_account_name_outside_ascii_signs_in(SignInMode mode)
    {
        await using var rig = await Rig.StartAsync(c => (c.Username, c.Password, c.SignIn) = ("użytkownik", "hasło", mode));

        await rig.UntilOnlineAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_wrong_password_is_tried_once_for_the_whole_replica(bool holder)
    {
        var host = new TestHost().With<IPluginConnectionOwnership>(new FakeOwnership { Grant = holder });
        await using var rig = await Rig.StartAsync(configure: c => c[OnvifConfig.PasswordKey] = "wrong", host: host);
        if (holder)
        {
            await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "refuses the sign-in");
        }

        for (var viewer = 0; viewer < 3; viewer++)
        {
            (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera)).Should().BeNull();
            (await rig.Plugin.GetMediaOriginAsync(Rig.Camera)).Should().BeNull();
        }

        rig.Simulator.Received.Count(call => call.Body.Contains("UsernameToken")).Should().Be(1);
    }

    [Theory]
    [InlineData("P5000000D")]
    [InlineData("-PT5S")]
    public async Task A_relay_with_an_absurd_delay_is_switched_and_the_command_succeeds(string delay)
    {
        await using var rig = await Rig.StartAsync(c => c.Relays[0] = new SimulatedRelay("relay_0", true, delay));
        await rig.UntilOnlineAsync(Rig.Relay);

        await rig.SendAsync(Rig.Relay, DeviceCommandValue.Toggle("switch.channels[0].isOn", true));

        await rig.UntilStateAsync<SwitchDevice>(Rig.Relay, s => s.Channels[0].IsOn, "a relay that is on");
    }

    [Fact]
    public async Task A_camera_clock_at_the_end_of_time_gives_a_clear_refusal()
    {
        await using var rig = await Rig.StartAsync(c =>
            c.ClockOffset = new DateTimeOffset(9999, 12, 31, 23, 0, 0, TimeSpan.Zero) - DateTimeOffset.UtcNow);

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "refuses the sign-in");
    }

    [Fact]
    public void Rings_without_an_end_are_told_apart_by_their_time()
    {
        var board = new SignalBoard();
        var start = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        bool Ring(int second, PropertyOperation operation = PropertyOperation.None) => board.Apply(
            new CameraReading(CameraSignal.Doorbell, "ring", true, operation, null, null) { OccurredAt = start.AddSeconds(second) }, start);

        new[] { Ring(0), Ring(1), Ring(2), Ring(30), Ring(90, PropertyOperation.Changed) }.Should().Equal(true, false, false, true, false);
    }
}
