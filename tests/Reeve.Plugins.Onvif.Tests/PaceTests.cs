using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Onvif.Simulator;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class PaceTests
{
    private static readonly OnvifTimings Normal = new() { DoubtfulSignIn = TimeSpan.FromSeconds(50) };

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
        await rig.UntilAsync(() => clock.WaitsExactly(Normal.DoubtfulSignIn), "the pause of a doubt");
        rig.Simulator.Count("GetServices").Should().Be(1);
        clock.Advance(Normal.DoubtfulSignIn);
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
            await PullUntilAsync(rig, clock, () => rig.Events(DeviceEventTypeTokens.Raw).Count == minute + 1, "an event");
        }

        rig.Simulator.Count("GetServices").Should().Be(asked);
        rig.Availability(Rig.Camera).Should().BeTrue();
        clock.Advance(Normal.Describe);
        await rig.UntilCalledAsync("GetServices", asked + 1);
    }

    [Theory]
    [InlineData(Misbehaviour.RefuseAccess)]
    [InlineData(Misbehaviour.HangUp)]
    public async Task A_camera_that_refused_the_sign_in_goes_offline_when_its_events_end_too(Misbehaviour end)
    {
        var (rig, clock) = await StartAsync(_ => { });
        await using var _ = rig;
        await RefuseTheDescriptionAsync(rig, clock);
        var asked = rig.Simulator.Count("GetServices");

        rig.Simulator.Change(c => c.Misbehaviours["PullMessages"] = end);
        rig.Simulator.Signal(Say.Crossing("Gate", 1));

        await PullUntilAsync(rig, clock, () => rig.Availability(Rig.Camera) is false, "the camera offline");
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "refuses the sign-in");
        rig.Simulator.Count("GetServices").Should().Be(asked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_short_break_leaves_a_camera_online_whose_sign_in_works(bool refusedBefore)
    {
        var (rig, clock) = await StartAsync(_ => { });
        await using var _ = rig;
        if (refusedBefore)
        {
            await RefuseTheDescriptionAsync(rig, clock);
            rig.Simulator.Change(c => c.Misbehaviours.Clear());
            clock.Advance(Normal.RefusedSignIn);
            await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
        }
        else
        {
            await ListenAsync(rig, clock);
        }

        var described = rig.Simulator.Count("GetServices");
        rig.Simulator.Change(c => c.Misbehaviours["PullMessages"] = Misbehaviour.HangUp);
        rig.Simulator.Signal(Say.Crossing("Gate", 1));
        await PullUntilAsync(rig, clock,
            () => clock.WaitsExactly(Normal.QuickRetry) || clock.WaitsExactly(Normal.Retry), "the pause after a break");
        rig.Simulator.Change(c => c.Misbehaviours.Clear());
        clock.Advance(Normal.Retry);

        await rig.UntilSubscribedAsync(2);
        await rig.UntilCalledAsync("GetServices", described + 1);
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
        rig.Host.Recorded.AvailabilityChanges.Should().OnlyContain(a => a.Online);
    }

    [Theory]
    [InlineData(Break.UnansweredPull)]
    [InlineData(Break.Restart)]
    [InlineData(Break.Outage)]
    public async Task One_refused_description_and_a_break_cost_no_more_than_the_break(Break kind)
    {
        var (rig, clock) = await StartAsync(_ => { });
        await using var _ = rig;
        await DoubtTheSignInAsync(rig, clock);
        rig.Simulator.Change(c => c.Misbehaviours.Clear());

        if (kind == Break.UnansweredPull)
        {
            rig.Simulator.Change(c => c.Misbehaviours["PullMessages"] = Misbehaviour.HangUp);
            rig.Simulator.Signal(Say.Crossing("Gate", 1));
        }
        else if (kind == Break.Restart)
        {
            rig.Simulator.Restart();
        }
        else
        {
            rig.Simulator.GoDown();
        }

        await PullUntilAsync(rig, clock,
            () => clock.WaitsExactly(Normal.QuickRetry) || clock.WaitsExactly(Normal.Retry), "the pause after a break");
        if (kind == Break.Outage)
        {
            await rig.UntilOnlineAsync(online: false);
            await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "not reachable");
            await rig.UntilAsync(() => clock.WaitsExactly(Normal.Retry), "the pause of a camera that is away");
        }

        rig.Simulator.ComeBack();
        rig.Simulator.Change(c => c.Misbehaviours.Clear());
        var back = clock.GetUtcNow();
        while (rig.Simulator.CreatedSubscriptions < 2)
        {
            await rig.UntilAsync(() => rig.Simulator.CreatedSubscriptions >= 2
                || clock.WaitsExactly(Normal.QuickRetry) || clock.WaitsExactly(Normal.Retry), "a new subscription");
            clock.Advance(Normal.QuickRetry);
            (clock.GetUtcNow() - back).Should().BeLessThan(Normal.DoubtfulSignIn / 2);
        }

        rig.Simulator.Signal(Say.Ring(false));
        rig.Simulator.Signal(Say.Ring(true));

        await PullUntilAsync(rig, clock, () => rig.Events(DeviceEventTypeTokens.CameraDoorbellPressed).Count == 1, "the ring");
        rig.Availability(Rig.Camera).Should().BeTrue();
        if (kind != Break.Outage)
        {
            rig.Host.Recorded.AvailabilityChanges.Should().OnlyContain(a => a.Online);
        }
    }

    [Fact]
    public async Task Refused_events_are_asked_for_again_soon_once_and_then_only_after_minutes()
    {
        var (rig, clock) = await StartAsync(_ => { });
        await using var _ = rig;
        await ListenAsync(rig, clock);
        rig.Simulator.Change(c => c.Misbehaviours["PullMessages"] = Misbehaviour.RefuseAccess);
        rig.Simulator.Signal(Say.Crossing("Gate", 1));

        await PullUntilAsync(rig, clock, () => clock.WaitsExactly(Normal.Retry), "the pause of a doubt");
        rig.Simulator.CreatedSubscriptions.Should().Be(1);
        clock.Advance(Normal.Retry);
        await rig.UntilAsync(() => clock.WaitsExactly(Normal.RefusedSignIn), "the long pause");

        rig.Simulator.CreatedSubscriptions.Should().Be(2);
        rig.Availability(Rig.Camera).Should().BeTrue();
    }

    [Fact]
    public async Task One_refusal_holds_the_picture_of_a_follower_for_a_minute_and_a_second_one_for_longer()
    {
        ManualClock? clock = null;
        await using var rig = await Rig.StartAsync(c => c.Misbehaviours["GetServices"] = Misbehaviour.RefuseAccess, timings: Normal,
            host: new TestHost().With<IPluginConnectionOwnership>(new FakeOwnership { Grant = false }),
            clock: host => clock = new ManualClock(host.Signal));
        var picture = () => rig.Plugin.GetPlaneIngestAsync(Rig.Camera).AsTask();

        (await picture()).Should().BeNull();
        clock!.Advance(Normal.DoubtfulSignIn);
        (await picture()).Should().BeNull();
        rig.Simulator.Change(c => c.Misbehaviours.Clear());
        clock.Advance(Normal.DoubtfulSignIn);
        (await picture()).Should().BeNull();
        clock.Advance(Normal.RefusedSignIn);
        (await picture()).Should().NotBeNull();

        rig.Simulator.Change(c => c.Misbehaviours["GetServices"] = Misbehaviour.RefuseAccess);
        clock.Advance(Normal.RefusedSignIn);
        (await picture()).Should().BeNull();
        rig.Simulator.Change(c => c.Misbehaviours.Clear());
        clock.Advance(Normal.DoubtfulSignIn);
        (await picture()).Should().NotBeNull();
    }

    [Theory]
    [InlineData(SignInMode.MessageDigest, true)]
    [InlineData(SignInMode.HttpDigest, true)]
    [InlineData(SignInMode.MessageDigest, false)]
    [InlineData(SignInMode.HttpDigest, false)]
    public async Task A_password_that_is_not_right_costs_few_refused_sign_ins(SignInMode mode, bool wasRight)
    {
        ManualClock? made = null;
        await using var rig = await Rig.StartAsync(c => c.SignIn = mode, c => c[OnvifConfig.PasswordKey] = wasRight ? c[OnvifConfig.PasswordKey] : "wr0ng",
            timings: Normal, clock: host => made = new ManualClock(host.Signal));
        var clock = made!;
        if (wasRight)
        {
            await ListenAsync(rig, clock);
            rig.Simulator.Change(c => c.Password = "another one");
            rig.Simulator.Signal(Say.Crossing("Gate", 1));
            await PullUntilAsync(rig, clock, () => clock.WaitsExactly(Normal.Retry), "the pause after refused events");
            clock.Advance(Normal.Retry);
        }

        await rig.UntilAsync(() => clock.WaitsExactly(Normal.DoubtfulSignIn), "the pause of a doubt");
        clock.Advance(Normal.DoubtfulSignIn);
        await rig.UntilAsync(() => clock.WaitsExactly(Normal.RefusedSignIn), "the long pause");

        rig.Simulator.RefusedSignIns.Should().Be(wasRight ? 3 : 2);
        await rig.UntilOnlineAsync(online: false);
    }

    [Fact]
    public async Task Refused_events_wait_for_an_accepted_description()
    {
        var (rig, clock) = await StartAsync(_ => { });
        await using var _ = rig;
        await ListenAsync(rig, clock);
        rig.Simulator.Change(c => c.Misbehaviours["PullMessages"] = c.Misbehaviours["GetServices"] = Misbehaviour.RefuseAccess);
        rig.Simulator.Signal(Say.Crossing("Gate", 1));

        await PullUntilAsync(rig, clock, () => clock.WaitsExactly(Normal.Retry), "the pause after refused events");
        clock.Advance(Normal.Retry);
        await rig.UntilAsync(() => clock.WaitsExactly(Normal.DoubtfulSignIn), "the pause of a doubt");
        rig.Simulator.CreatedSubscriptions.Should().Be(1);
        rig.Simulator.Count("Unsubscribe").Should().Be(0);

        rig.Simulator.Change(c => c.Misbehaviours.Clear());
        clock.Advance(Normal.DoubtfulSignIn);
        await rig.UntilAsync(() => rig.Simulator.CreatedSubscriptions == 2, "the events again");
    }

    public enum Break
    {
        UnansweredPull,
        Restart,
        Outage,
    }

    private static async Task RefuseTheDescriptionAsync(Rig rig, ManualClock clock)
    {
        await DoubtTheSignInAsync(rig, clock);
        clock.Advance(Normal.DoubtfulSignIn);
        await rig.UntilAsync(() => clock.WaitsExactly(Normal.RefusedSignIn), "the long pause");
    }

    private static async Task DoubtTheSignInAsync(Rig rig, ManualClock clock)
    {
        await ListenAsync(rig, clock);
        rig.Simulator.Change(c => c.Misbehaviours["GetServices"] = Misbehaviour.RefuseAccess);
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "fails to tell its settings");
        await rig.UntilAsync(() => clock.WaitsExactly(Normal.DoubtfulSignIn), "the pause of a doubt");
    }

    private static async Task ListenAsync(Rig rig, ManualClock clock)
    {
        await PullUntilAsync(rig, clock, () => rig.Availability(Rig.Camera) is true, "the camera online");
        rig.Simulator.Signal(Say.Crossing("Gate", 0));
        await PullUntilAsync(rig, clock, () => rig.Events(DeviceEventTypeTokens.Raw).Count == 1, "an event");
    }

    private static async Task PullUntilAsync(Rig rig, ManualClock clock, Func<bool> holds, string what)
    {
        while (!holds())
        {
            await rig.UntilAsync(() => holds() || clock.WaitsExactly(Normal.PullSpacing), what);
            if (!holds())
            {
                clock.Advance(Normal.PullSpacing);
            }
        }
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
