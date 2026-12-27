using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.Onvif.Simulator;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class InteractionTests
{
    private static readonly OnvifTimings Asking = Rig.Fast with { Confirm = TimeSpan.FromMilliseconds(100) };

    private static Task<ConfigFlowResult> RunAsync(Rig rig, string action)
    {
        var flow = ((IInstanceActionFlowProvider)rig.Plugin).InstanceActionFlows.Single(f => f.ActionId == action);
        return flow.SubmitAsync(flow.StartStep.Id, new Dictionary<string, object?>(), null!, CancellationToken.None);
    }

    private static async Task UntilAnsweredAsync(Rig rig, int questions)
    {
        await rig.UntilCalledAsync("SetSynchronizationPoint", rig.Simulator.Count("SetSynchronizationPoint") + questions);
        await rig.UntilCalledAsync("PullMessages", rig.Simulator.Count("PullMessages") + 2);
    }

    [Fact]
    public async Task One_press_rings_once_however_often_the_camera_repeats_it_when_asked()
    {
        await using var rig = await Rig.StartAsync(c => c.RepeatOperation = "", timings: Asking);
        await rig.UntilOnlineAsync();
        rig.Simulator.Report("ring", Say.Ring(true), "");
        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the press");

        for (var minute = 1; minute <= 2; minute++)
        {
            rig.Simulator.Change(c => c.ClockOffset += TimeSpan.FromSeconds(12));
            await UntilAnsweredAsync(rig, 2);
        }

        rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Should().ContainSingle();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Changed")]
    public async Task A_new_subscription_does_not_ring_for_an_old_press(string operation)
    {
        await using var rig = await Rig.StartAsync(c => c.RepeatOperation = operation);
        await rig.UntilOnlineAsync();
        rig.Simulator.Report("ring", Say.Ring(true), operation);
        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the press");

        rig.Simulator.Restart();
        await rig.UntilSubscribedAsync(2);
        rig.Simulator.Signal(Say.Crossing("Gate", 1));
        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.Raw).Count == 1, "an event on the new subscription");

        rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Should().ContainSingle();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Changed")]
    public async Task A_first_press_rings_while_the_answer_to_a_question_is_awaited(string operation)
    {
        await using var rig = await Rig.StartAsync(c => c.RepeatOperation = operation, timings: Asking);
        await rig.UntilOnlineAsync();
        rig.Simulator.Report("motion", Say.Motion(true));
        await UntilAnsweredAsync(rig, 2);

        rig.Simulator.Report("ring", Say.Ring(true), operation);

        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the first press");
    }

    [Fact]
    public async Task A_first_press_rings_when_only_the_answer_to_a_question_tells_it()
    {
        await using var rig = await Rig.StartAsync(timings: Asking);
        await rig.UntilOnlineAsync();
        rig.Simulator.Report("motion", Say.Motion(true));
        rig.Simulator.Report("ring", Say.Ring(false));
        await UntilAnsweredAsync(rig, 2);

        rig.Simulator.RememberSilently("ring", Say.Ring(true));

        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the first press");
        await UntilAnsweredAsync(rig, 2);
        rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Should().ContainSingle();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Changed")]
    public async Task A_ring_the_camera_never_ends_is_over_once_an_answer_leaves_it_out(string operation)
    {
        await using var rig = await Rig.StartAsync(c => c.RepeatsStates = false, timings: Asking);
        await rig.UntilOnlineAsync();
        rig.Simulator.Signal(Say.Motion(true));
        await UntilAnsweredAsync(rig, 1);
        rig.Simulator.Signal(Say.Ring(true), operation);
        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the first press");
        await UntilAnsweredAsync(rig, 3);

        rig.Simulator.Signal(Say.Ring(true), operation);

        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 2, "the next press");
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("Changed", true)]
    [InlineData("Initialized", true)]
    [InlineData("", false)]
    public async Task A_first_press_rings_while_a_new_subscription_settles(string operation, bool toldOff)
    {
        await using var rig = await Rig.StartAsync(c => c.RepeatOperation = operation);
        await rig.UntilOnlineAsync();
        if (toldOff)
        {
            rig.Simulator.Report("ring", Say.Ring(false));
        }

        await rig.UntilCalledAsync("PullMessages", rig.Simulator.Count("PullMessages") + 3);

        rig.Simulator.RememberSilently("ring", Say.Ring(true));
        rig.Simulator.Restart();

        await rig.UntilSubscribedAsync(2);
        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the first press");
    }

    [Fact]
    public async Task A_first_press_rings_when_the_connection_breaks_before_a_settled_pull_was_answered()
    {
        await using var rig = await Rig.StartAsync(c => c.RepeatOperation = "", timings: Rig.Fast with { Pull = TimeSpan.FromSeconds(40) });
        await rig.UntilOnlineAsync();

        rig.Simulator.RememberSilently("ring", Say.Ring(true));
        rig.Simulator.Restart();

        await rig.UntilSubscribedAsync(2);
        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the first press");
    }

    [Fact]
    public async Task A_ring_found_after_a_long_silence_is_not_taken_for_a_new_press()
    {
        await using var rig = await Rig.StartAsync(c => c.RepeatOperation = "", timings: Rig.Fast with { RingMemory = TimeSpan.Zero });
        await rig.UntilOnlineAsync();
        rig.Simulator.Report("ring", Say.Ring(false));
        await rig.UntilCalledAsync("PullMessages", rig.Simulator.Count("PullMessages") + 3);

        rig.Simulator.RememberSilently("ring", Say.Ring(true));
        rig.Simulator.Restart();
        await rig.UntilSubscribedAsync(2);
        rig.Simulator.Signal(Say.Crossing("Gate", 1));
        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.Raw).Count == 1, "an event on the new subscription");

        rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Should().BeEmpty();
    }

    [Fact]
    public async Task A_storage_that_takes_nothing_leaves_the_memory_alone_and_warns_once()
    {
        var storage = Substitute.For<IObjectStorage>();
        storage.GetBytesAsync(default!, default).ReturnsForAnyArgs(Task.FromResult<byte[]?>(null));
        storage.PutBytesAsync(default!, default, default, default).ReturnsForAnyArgs(Task.FromException(new IOException("read-only")));
        await using var rig = await Rig.StartAsync(host: new TestHost().WithStorage(storage));
        await rig.UntilOnlineAsync(Rig.Relay);
        rig.Simulator.Change(c => c.Profiles.Insert(0, new SimulatedProfile("a", "Large", "H264", 3840, 2160)));
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy, "Its profiles: Large");
        rig.Plugin.GetHealth().Message.Should().Contain("profile MainStream");

        rig.Simulator.Change(c => c.SerialNumber = "SN-0002");
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "Another camera");
        rig.Host.LogLines.Count(line => line.Contains("read-only")).Should().Be(1);
    }

    [Fact]
    public async Task Another_camera_is_not_restarted()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync();
        rig.Simulator.Change(c => c.SerialNumber = "SN-0002");

        var result = await RunAsync(rig, "restart-camera");

        result.Should().BeOfType<ConfigFlowResult.Error>();
        rig.Simulator.Read(c => c.Restarts).Should().Be(0);
    }

    [Fact]
    public async Task A_restart_says_that_nothing_was_sent_when_the_camera_does_not_tell_who_it_is()
    {
        await using var rig = await Rig.StartAsync(timings: Rig.Fast with { Request = TimeSpan.FromSeconds(1) });
        await rig.UntilOnlineAsync();
        rig.Simulator.Change(c => c.Misbehaviours["GetDeviceInformation"] = Misbehaviour.NoAnswer);

        var result = await RunAsync(rig, "restart-camera");

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("nothing was sent").And.NotContain("may be restarting");
        rig.Simulator.Count("SystemReboot").Should().Be(0);
    }

    [Fact]
    public async Task Accepting_a_camera_while_none_answers_keeps_the_list_of_devices()
    {
        var storage = TestHost.NewStorage();
        await using (var first = await Rig.StartAsync(host: new TestHost().WithStorage(storage)))
        {
            await first.UntilOnlineAsync(Rig.Relay);
            await first.Plugin.TriggerResyncAsync(CancellationToken.None);
            await first.UntilAsync(() => first.Host.Recorded.Discovered.Count(d => d.SourceId == Rig.Relay) == 2, "a second round");
            await first.UntilCalledAsync("GetServices", 2);
            (await RunAsync(first, "replace-camera")).Should().BeOfType<ConfigFlowResult.Finish>();
        }

        await using var rig = await Rig.StartAsync(
            c => c.Misbehaviours["GetServices"] = c.Misbehaviours["GetCapabilities"] = Misbehaviour.ServerError,
            host: new TestHost().WithStorage(storage));

        await rig.UntilOnlineAsync(Rig.Relay, online: false);
    }

    [Fact]
    public async Task Accepting_a_camera_says_so_when_the_storage_refuses()
    {
        var storage = Substitute.For<IObjectStorage>();
        storage.GetBytesAsync(default!, default).ReturnsForAnyArgs(Task.FromResult<byte[]?>(null));
        storage.PutBytesAsync(default!, default, default, default).ReturnsForAnyArgs(Task.FromException(new IOException("read-only")));
        storage.DeleteAsync(default!, default).ReturnsForAnyArgs(Task.FromException<bool>(new IOException("read-only")));
        await using var rig = await Rig.StartAsync(host: new TestHost().WithStorage(storage));

        (await RunAsync(rig, "replace-camera")).Should().BeOfType<ConfigFlowResult.Error>();
    }

    [Theory]
    [InlineData("GetServices")]
    [InlineData("GetProfiles")]
    public async Task One_refusal_on_the_way_to_the_picture_touches_nothing_else(string operation)
    {
        await using var rig = await Rig.StartAsync(timings: Rig.Fast with { Media = TimeSpan.FromMilliseconds(1) });
        await rig.UntilOnlineAsync();
        rig.Simulator.Change(c => c.Misbehaviours[operation] = Misbehaviour.RefuseAccess);
        await rig.UntilAsync(() => rig.Plugin.GetPlaneIngestAsync(Rig.Camera).AsTask().GetAwaiter().GetResult() is null, "a refused picture");
        rig.Simulator.Change(c => c.Misbehaviours.Clear());

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        rig.Simulator.Signal(Say.Ring(true));

        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the ring");
        rig.Host.Recorded.AvailabilityChanges.Should().OnlyContain(a => a.Online);
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
        await rig.UntilAsync(() => rig.Plugin.GetPlaneIngestAsync(Rig.Camera).AsTask().GetAwaiter().GetResult() is not null, "the picture again");
    }

    [Fact]
    public async Task A_refused_description_leaves_a_camera_online_whose_events_work()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync();
        await rig.UntilCalledAsync("PullMessages", rig.Simulator.Count("PullMessages") + 1);
        rig.Simulator.Change(c => c.Misbehaviours["GetServices"] = Misbehaviour.RefuseAccess);
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "fails to tell its settings");

        rig.Simulator.Signal(Say.Ring(true));

        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the ring");
        rig.Host.Recorded.AvailabilityChanges.Should().OnlyContain(a => a.Online);
    }

    [Fact]
    public async Task A_replica_refused_the_picture_still_takes_the_camera_over()
    {
        var ownership = new FakeOwnership { Grant = false };
        await using var rig = await Rig.StartAsync(
            c => c.Misbehaviours["GetServices"] = Misbehaviour.RefuseAccess, host: new TestHost().With<IPluginConnectionOwnership>(ownership));
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera)).Should().BeNull();
        rig.Simulator.Change(c => c.Misbehaviours.Clear());

        ownership.Grant = true;

        await rig.UntilOnlineAsync();
        rig.Host.Recorded.AvailabilityChanges.Should().OnlyContain(a => a.Online);
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_camera_that_never_answers_the_question_is_not_asked_for_ever_and_its_events_go_on()
    {
        await using var rig = await Rig.StartAsync(c => c.Misbehaviours["SetSynchronizationPoint"] = Misbehaviour.NoAnswer,
            timings: Asking with { Question = TimeSpan.FromMilliseconds(80) });
        await rig.UntilOnlineAsync();
        rig.Simulator.Report("motion", Say.Motion(true));
        await rig.UntilCalledAsync("SetSynchronizationPoint", 3);

        for (var i = 1; i <= 8; i++)
        {
            await rig.UntilCalledAsync("PullMessages", rig.Simulator.Count("PullMessages") + 1);
            rig.Simulator.Signal(Say.Crossing("Gate", i));
            await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.Raw).Count == i, "an event");
        }

        rig.Simulator.Count("SetSynchronizationPoint").Should().Be(3);
        rig.Simulator.CreatedSubscriptions.Should().Be(1);
    }

    [Fact]
    public async Task A_ring_the_host_did_not_take_at_first_is_delivered_when_it_does()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync();
        await rig.UntilCalledAsync("PullMessages", rig.Simulator.Count("PullMessages") + 1);
        rig.Host.Events.RefusesEvents = true;
        rig.Simulator.Signal(Say.Ring(true));
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "Reporting the camera to Reeve failed");

        rig.Host.Events.RefusesEvents = false;

        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the ring");
    }

    [Fact]
    public async Task A_camera_whose_clock_starts_at_the_zero_of_ntp_is_served()
    {
        await using var rig = await Rig.StartAsync(c =>
            c.ClockOffset = new DateTimeOffset(1900, 1, 1, 1, 0, 0, TimeSpan.Zero) - DateTimeOffset.UtcNow);

        await rig.UntilOnlineAsync();
    }
}
