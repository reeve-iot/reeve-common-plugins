using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Onvif.Simulator;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class PaceTests
{
    private static readonly OnvifTimings Normal = new();

    private static async Task<(Rig Rig, ManualClock Clock)> StartAsync(Action<CameraModel> model)
    {
        ManualClock? clock = null;
        var rig = await Rig.StartAsync(model, timings: Normal, clock: host => clock = new ManualClock(host.Signal));
        return (rig, clock!);
    }

    [Fact]
    public async Task A_camera_that_answers_every_pull_at_once_is_asked_at_a_steady_pace()
    {
        var (rig, clock) = await StartAsync(c => c.AnswersPullsAtOnce = true);
        await using var _ = rig;

        for (var pulls = 1; pulls <= 5; pulls++)
        {
            await rig.UntilAsync(() => clock.WaitsExactly(Normal.PullSpacing), "the pause after a pull");
            rig.Simulator.Count("PullMessages").Should().Be(pulls);
            clock.Advance(Normal.PullSpacing);
            await rig.UntilCalledAsync("PullMessages", pulls + 1);
        }
    }

    [Theory]
    [InlineData("CreatePullPointSubscription")]
    [InlineData("PullMessages")]
    public async Task Failing_events_are_tried_again_after_a_pause(string operation)
    {
        var (rig, clock) = await StartAsync(c => c.Misbehaviours[operation] = Misbehaviour.Refuse);
        await using var _ = rig;

        for (var tries = 1; tries <= 3; tries++)
        {
            await rig.UntilAsync(() => clock.WaitsExactly(Normal.Retry), "the pause after a failure");
            rig.Simulator.Count("CreatePullPointSubscription").Should().Be(tries);
            clock.Advance(Normal.Retry);
            await rig.UntilCalledAsync("CreatePullPointSubscription", tries + 1);
        }
    }

    [Fact]
    public async Task A_refused_sign_in_is_not_repeated_for_minutes_even_when_a_resync_asks_for_it()
    {
        var (rig, clock) = await StartAsync(c => c.Misbehaviours["GetProfiles"] = Misbehaviour.RefuseAccess);
        await using var _ = rig;
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "refuses the sign-in");
        await rig.UntilAsync(() => clock.WaitsExactly(Normal.RefusedSignIn), "the long pause");
        var asked = rig.Simulator.Count("GetServices");

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        clock.Advance(Normal.RefusedSignIn - TimeSpan.FromSeconds(1));
        await rig.UntilAsync(() => clock.WaitsExactly(Normal.Beat), "another beat");

        rig.Simulator.Count("GetServices").Should().Be(asked);
        clock.Advance(TimeSpan.FromSeconds(1));
        await rig.UntilCalledAsync("GetServices", asked + 1);
    }

    [Fact]
    public async Task A_refused_sign_in_is_not_repeated_for_minutes_while_events_arrive()
    {
        var (rig, clock) = await StartAsync(_ => { });
        await using var _ = rig;
        await RefuseTheDescriptionAsync(rig, clock);
        var asked = rig.Simulator.Count("GetServices");

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        for (var minute = 1; minute < 5; minute++)
        {
            clock.Advance(Normal.Describe);
            rig.Simulator.Signal(Say.Crossing("Gate", minute));
            await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.Raw).Count == minute + 1, "an event");
            await rig.UntilAsync(() => clock.WaitsExactly(Normal.PullSpacing), "the pause after a pull");
        }

        rig.Simulator.Count("GetServices").Should().Be(asked);
        rig.Availability(Rig.Camera).Should().BeTrue();
        clock.Advance(Normal.Describe);
        await rig.UntilCalledAsync("GetServices", asked + 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_camera_that_refused_the_sign_in_goes_offline_when_its_events_end_too(bool answers)
    {
        var (rig, clock) = await StartAsync(_ => { });
        await using var _ = rig;
        await RefuseTheDescriptionAsync(rig, clock);
        var asked = rig.Simulator.Count("GetServices");

        if (answers)
        {
            rig.Simulator.Change(c => c.Misbehaviours["PullMessages"] = Misbehaviour.RefuseAccess);
        }
        else
        {
            rig.Simulator.GoDown();
        }

        clock.Advance(Normal.PullSpacing);

        await rig.UntilOnlineAsync(online: false);
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "refuses the sign-in");
        rig.Simulator.Count("GetServices").Should().Be(asked);
    }

    private static async Task RefuseTheDescriptionAsync(Rig rig, ManualClock clock)
    {
        while (rig.Availability(Rig.Camera) is not true)
        {
            await rig.UntilAsync(() => rig.Availability(Rig.Camera) is true || clock.WaitsExactly(Normal.PullSpacing), "the next pull");
            clock.Advance(Normal.PullSpacing);
        }

        rig.Simulator.Signal(Say.Crossing("Gate", 0));
        await rig.UntilAsync(() => rig.Events(DeviceEventTypeTokens.Raw).Count == 1, "an event");
        await rig.UntilAsync(() => clock.WaitsExactly(Normal.PullSpacing), "the pause after a pull");
        rig.Simulator.Change(c => c.Misbehaviours["GetServices"] = Misbehaviour.RefuseAccess);
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "fails to tell its settings");
        await rig.UntilAsync(() => clock.WaitsExactly(Normal.RefusedSignIn), "the long pause");
    }

    [Fact]
    public async Task A_camera_that_does_not_answer_is_asked_again_after_a_pause()
    {
        var (rig, clock) = await StartAsync(c => c.Misbehaviours["GetServices"] = Misbehaviour.ServerError);
        await using var _ = rig;
        rig.Simulator.Change(c => c.Misbehaviours["GetCapabilities"] = Misbehaviour.ServerError);
        await rig.UntilAsync(() => clock.Waits(Normal.Describe), "a pause");
        await rig.UntilCalledAsync("GetServices", 1);

        rig.Simulator.Count("GetServices").Should().Be(1);
    }
}
