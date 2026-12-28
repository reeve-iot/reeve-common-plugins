using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Tests;

public sealed class RequestLimitTests
{
    private const string OperationState = "BSH.Common.Status.OperationState";
    private const string Run = "BSH.Common.EnumType.OperationState.Run";
    private const string DoorState = "BSH.Common.Status.DoorState";
    private const string DoorOpen = "BSH.Common.EnumType.DoorState.Open";
    private const string ChildLock = "BSH.Common.Setting.ChildLock";

    private static readonly SimulatedError LimitReached = new(429, "429", "1000 calls in 1 day", RetryAfter: 7200);

    private static bool IsRead(SimulatedRequest request, string resource)
        => request.Method == "GET" && request.Path.EndsWith(resource, StringComparison.Ordinal);

    private static async Task<Rig> ReconnectedWhileReadsAreRefusedAsync()
    {
        var rig = await Rig.StartAsync(["Washer"], rig => rig.Simulator.SetStatus("Washer", OperationState, Run));
        rig.Simulator.Fail = request => IsRead(request, "/homeappliances") ? LimitReached : null;
        rig.Simulator.CutStreams();
        await rig.StreamOpenAsync(count: 2);
        await Awaiting.Eventually(() => rig.Plugin.GetHealth().Message!.Contains("used up until"), "the refused read");
        return rig;
    }

    [Fact]
    public async Task Events_are_applied_while_a_read_waits_for_the_limit()
    {
        await using var rig = await ReconnectedWhileReadsAreRefusedAsync();
        var requests = rig.Simulator.Received.Count;

        var state = await rig.ApplianceAfterAsync("Washer", "NOTIFY", (ChildLock, true));

        state.Property(ChildLock).Should().Be("true");
        rig.Simulator.Received.Should().HaveCount(requests);
    }

    [Fact]
    public async Task While_a_read_waits_only_values_reported_since_are_shown()
    {
        await using var rig = await ReconnectedWhileReadsAreRefusedAsync();
        var id = rig.Id("Washer");
        (await rig.ApplianceAfterAsync("Washer", "NOTIFY", (ChildLock, true))).OperationalState.Should().Be("running");

        await rig.Until(() => rig.Latest<ApplianceDevice>(id)!.OperationalState is null, "the old state to go");

        rig.Latest<ApplianceDevice>(id)!.Property(ChildLock).Should().Be("true");
        rig.ReportedOnline(id).Should().BeTrue();
        (await rig.ApplianceAfterAsync("Washer", "STATUS", (OperationState, Run))).OperationalState.Should().Be("running");
    }

    [Fact]
    public async Task The_health_says_that_reads_wait_and_the_read_follows_when_the_limit_frees()
    {
        await using var rig = await ReconnectedWhileReadsAreRefusedAsync();
        rig.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.Degraded && health.Message!.Contains("request limit of Home Connect is used up until"));
        rig.Simulator.SetStatus("Washer", DoorState, DoorOpen);
        rig.Simulator.Fail = _ => null;

        for (var minute = 0; minute < 121; minute++)
        {
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            await rig.ApplianceAfterAsync("Washer", "NOTIFY");
        }

        await rig.ConnectedAsync();
        rig.Latest<ApplianceDevice>(rig.Id("Washer"))!.OperationalState.Should().Be("running");
        rig.Simulator.StreamsOpened.Should().Be(2);
    }

    [Fact]
    public async Task A_refused_read_of_one_appliance_leaves_the_stream_and_the_other_appliances_alone()
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"]);
        await rig.GoesOfflineAsync("Dryer");
        rig.Simulator.Fail = request => IsRead(request, "/settings") ? LimitReached : null;

        await rig.Simulator.SendAsync("Dryer", "CONNECTED");
        await rig.Until(() => rig.Simulator.Count("GET", $"/api/homeappliances/{rig.Id("Dryer")}/settings") == 2, "the refused read");
        await rig.ApplianceAfterAsync("Washer", "NOTIFY", (ChildLock, true));

        rig.Simulator.StreamsOpened.Should().Be(1);
        rig.ReportedOnline(rig.Id("Washer")).Should().BeTrue();
    }

    [Fact]
    public async Task An_option_is_refused_while_it_is_not_known_which_program_runs()
    {
        await using var rig = await ReconnectedWhileReadsAreRefusedAsync();
        var id = rig.Id("Washer");
        await rig.Until(() => rig.Latest<ApplianceDevice>(id)!.OperationalState is null, "the old state to go");
        var option = () => rig.Plugin.SendDeviceCommandAsync(
            id, "setOption", """{"key":"BSH.Common.Option.Duration","value":600}""", CancellationToken.None);
        var mode = () => rig.SendAsync(id, DeviceType.Appliance, DeviceCommandValue.OpenEnum("appliance.mode", "wool"));

        await option.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not known which programme is running*Nothing was sent*");
        await mode.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not known which programme is running*");
        await rig.ApplianceAfterAsync("Washer", "NOTIFY", ("BSH.Common.Root.ActiveProgram", "LaundryCare.Washer.Program.Cotton"));
        rig.Simulator.Writes.Should().BeEmpty();

        rig.Plugin.GetHealth().Message.Should().Contain("used up until");
        await option.Should().ThrowAsync<InvalidOperationException>().WithMessage("*rate limit*", "only the limit stops it now");
    }

    [Fact]
    public async Task An_event_that_arrives_during_a_read_wins_over_the_older_answer()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        var id = rig.Id("Washer");
        await rig.GoesOfflineAsync("Washer");
        rig.Simulator.Fail = request =>
        {
            if (IsRead(request, "/status"))
            {
                rig.Simulator.SetStatus("Washer", OperationState, "BSH.Common.EnumType.OperationState.Ready");
            }
            else if (IsRead(request, "/programs"))
            {
                rig.Simulator.SendAsync("Washer", "STATUS", (OperationState, Run)).GetAwaiter().GetResult();
            }

            return null;
        };

        await rig.Simulator.SendAsync("Washer", "CONNECTED");

        await rig.Until(() => rig.ReportedOnline(id) == true, "the washer to be back");
        await rig.Until(() => rig.Latest<ApplianceDevice>(id)!.OperationalState == "running", "the newer state");
    }

    [Theory]
    [InlineData(10, 409, "/programs")]
    [InlineData(10, 409, "/settings", "/status", "/programs", "/commands")]
    [InlineData(3, 409, "/settings", "/programs")]
    [InlineData(2, 409, "/status", "/programs")]
    [InlineData(10, 500, "/settings")]
    public async Task Refused_reads_stay_below_ten_failures_in_a_row_within_ten_minutes(int appliances, int status, params string[] parts)
    {
        string[] types = ["Dishwasher", "Washer", "Dryer", "Oven", "CoffeeMaker", "Hood", "WasherDryer", "Hob", "AirConditioner", "Microwave"];
        await using var rig = await Rig.StartAsync(types[..appliances]);
        var inARow = new List<DateTimeOffset>();
        var longest = 0;
        rig.Simulator.Fail = request =>
        {
            var fails = parts.Any(part => IsRead(request, part));
            inARow.RemoveAll(at => !fails || rig.Clock.GetUtcNow() - at >= TimeSpan.FromMinutes(10));
            if (!fails)
            {
                return null;
            }

            inARow.Add(rig.Clock.GetUtcNow());
            longest = Math.Max(longest, inARow.Count);
            return new SimulatedError(status, $"{status}", "Not now");
        };
        rig.Simulator.CutStreams();
        await rig.StreamOpenAsync(count: 2);

        for (var step = 0; step < 4 * 45; step++)
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(20));
            await rig.ApplianceAfterAsync(types[0], "NOTIFY");
        }

        longest.Should().BeInRange(1, 8, "commands keep room below the block at ten");
        var stop = () => rig.SendAsync(rig.Id(types[0]), DeviceType.Appliance, DeviceCommandValue.Enum("appliance.command", "stop"));
        await stop.Should().NotThrowAsync();
    }

    [Fact]
    public void A_success_or_ten_minutes_end_the_pause_after_failures()
    {
        var clock = new ManualClock();
        var budget = new Protocol.RequestBudget(clock);
        FailFiveTimes();
        budget.ReadsResumeAt(1).Should().Be(clock.GetUtcNow() + TimeSpan.FromMinutes(10));

        clock.Advance(TimeSpan.FromMinutes(10));
        budget.ReadsResumeAt(1).Should().BeNull();
        FailFiveTimes();
        budget.ReadsResumeAt(1).Should().NotBeNull();
        budget.Accepted();

        budget.ReadsResumeAt(4).Should().BeNull();

        void FailFiveTimes() => Enumerable.Range(0, 5).ToList().ForEach(_ => budget.Failed());
    }

    [Fact]
    public async Task Restarts_in_a_row_stay_below_the_limit_of_a_minute()
    {
        var sent = new List<DateTimeOffset>();
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"], rig => rig.Simulator.Fail = _ =>
        {
            lock (sent)
            {
                sent.Add(rig.Clock.GetUtcNow());
            }

            return null;
        });

        for (var restart = 0; restart < 8; restart++)
        {
            await rig.RestartAsync();
            await rig.ConnectedAsync();
        }

        sent.Max(start => sent.Count(at => at >= start && at < start + TimeSpan.FromMinutes(1))).Should().BeLessThanOrEqualTo(50);
    }

    [Fact]
    public async Task After_a_restart_a_used_up_limit_still_holds()
    {
        await using var rig = await ReconnectedWhileReadsAreRefusedAsync();
        rig.Simulator.Fail = _ => null;

        await rig.RestartAsync();
        await Awaiting.Eventually(() => rig.Plugin.GetHealth().Message!.Contains("used up until"), "the pause");

        rig.Simulator.Count("GET", "/api/homeappliances").Should().Be(2);
        rig.Simulator.StreamsOpened.Should().Be(2);
    }
}
