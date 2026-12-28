using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.LgThinQ.Simulator;

namespace Reeve.Plugins.LgThinQ.Tests;

public sealed class SlowCloudTests
{
    private static readonly TimeSpan OneRefresh = TimeSpan.FromMinutes(61);

    private readonly TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Rig Patient(params string[] fixtures) => new(fixtures) { RequestTimeout = TimeSpan.FromMinutes(10) };

    private static bool IsStateOf(SimulatedCall call, SimulatedAppliance appliance) => call.Path == $"/devices/{appliance.Id}/state";

    private async Task HangOnStateAsync(Rig rig, SimulatedAppliance hanging)
    {
        var reads = rig.CallsTo($"/devices/{hanging.Id}/state");
        rig.Cloud.Delay = call => IsStateOf(call, hanging) ? answer.Task : Task.CompletedTask;
        await rig.PassAsync(OneRefresh, () => rig.CallsTo($"/devices/{hanging.Id}/state") > reads, "the reading LG does not answer");
    }

    private static Task SendAsync(Rig rig, SimulatedAppliance hood, double percent) => rig.Plugin.SendDeviceCommandAsync(
        $"lg-thinq:{hood.Id}", DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", percent)), CancellationToken.None);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_command_does_not_wait_for_a_reading_lg_does_not_answer(int hanging)
    {
        await using var rig = Patient("washer", "hood");
        await rig.StartAsync();
        var hood = rig.Cloud.Appliances[1];
        await HangOnStateAsync(rig, rig.Cloud.Appliances[hanging]);

        var command = SendAsync(rig, hood, 100);

        await rig.Signal.UntilAsync(() => rig.Sink.CanonicalStateChanges.Any(change => change.State is FanDevice { Percent: 100 }), "the hood at full speed");
        answer.SetResult();
        await command;
    }

    [Fact]
    public async Task A_pushed_report_does_not_wait_for_a_reading_lg_does_not_answer_and_survives_its_answer()
    {
        await using var rig = Patient("hood");
        await rig.StartAsync();
        await HangOnStateAsync(rig, rig.Appliance);

        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse("""{"ventilation":{"fanSpeed":4}}""")!);
        await rig.UntilStateAsync<FanDevice>(state => state.Percent == 80, "the pushed speed");
        var published = rig.Sink.CanonicalStateChanges.Count;
        answer.SetResult();

        await rig.Signal.UntilAsync(() => rig.Sink.CanonicalStateChanges.Count >= published + 2, "the answer published");
        rig.State<FanDevice>().Percent.Should().Be(80);
    }

    [Fact]
    public async Task A_reading_that_began_before_a_command_does_not_undo_it()
    {
        await using var rig = Patient("hood");
        rig.Cloud.PublishesReports = false;
        await rig.StartAsync();
        var published = rig.Sink.CanonicalStateChanges.Count;
        var old = rig.Appliance.State.DeepClone();
        await HangOnStateAsync(rig, rig.Appliance);

        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));
        var applied = rig.Appliance.State;
        rig.Appliance.State = old;
        rig.Cloud.Delay = call =>
        {
            rig.Appliance.State = applied;
            return Task.CompletedTask;
        };
        var reads = rig.CallsTo("/state");
        answer.SetResult();

        await rig.Signal.UntilAsync(() => rig.CallsTo("/state") > reads && rig.Sink.CanonicalStateChanges.Count > published, "the reading after the command");
        rig.Sink.CanonicalStateChanges.Skip(published).Select(change => change.State).OfType<FanDevice>().Should().OnlyContain(fan => fan.Percent == 100);
    }

    [Fact]
    public async Task A_reading_due_during_a_slow_command_neither_spins_nor_gets_lost()
    {
        await using var rig = new Rig("hood", "washer") { RequestTimeout = TimeSpan.FromMinutes(10), ConfirmationDelay = TimeSpan.FromMinutes(5) };
        rig.Cloud.PublishesReports = false;
        await rig.StartAsync();
        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 40));
        rig.Cloud.Delay = call => call.Method == "POST" ? answer.Task : Task.CompletedTask;
        var second = rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));
        await rig.Signal.UntilAsync(() => rig.Cloud.Controls().Count == 2, "the second command on its way");
        var reads = rig.CallsTo($"/devices/{rig.Appliance.Id}/state");

        await rig.StepAsync(TimeSpan.FromMinutes(6));
        var steps = rig.Steps;
        for (var percent = 1; percent <= 30; percent++)
        {
            await rig.Cloud.ReportAsync(rig.Cloud.Appliances[1], new JsonObject { ["timer"] = new JsonObject { ["remainMinute"] = percent } });
            var acknowledged = percent;
            await rig.Signal.UntilAsync(() => rig.Cloud.Push.Acknowledged >= acknowledged, "a report taken meanwhile");
        }

        rig.Steps.Should().BeLessThan(steps + 10);
        rig.CallsTo($"/devices/{rig.Appliance.Id}/state").Should().Be(reads);
        answer.SetResult();
        await second;
        await rig.PassAsync(TimeSpan.FromMinutes(6), () => rig.State<FanDevice>().Percent == 100, "the reading after the second command");
    }

    [Fact]
    public async Task A_reading_due_during_a_command_that_finds_the_appliance_offline_still_takes_place()
    {
        await using var rig = new Rig("hood") { RequestTimeout = TimeSpan.FromMinutes(120) };
        await rig.StartAsync();
        rig.Cloud.ErrorFor = call => call.Method == "POST" && call.Path.EndsWith("/control", StringComparison.Ordinal) ? "1222" : null;
        rig.Cloud.Delay = call => call.Path.EndsWith("/control", StringComparison.Ordinal) ? answer.Task : Task.CompletedTask;
        var command = rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));
        await rig.Signal.UntilAsync(() => rig.CallsTo("/control") == 1, "the command on its way");
        await rig.StepAsync(OneRefresh);
        var reads = rig.CallsTo($"/devices/{rig.Appliance.Id}/state");

        answer.SetResult();

        await command.Awaiting(sent => sent).Should().ThrowAsync<InvalidOperationException>();
        await rig.Signal.UntilAsync(() => rig.CallsTo($"/devices/{rig.Appliance.Id}/state") == reads + 1, "the reading that was due");
    }

    [Theory]
    [InlineData(0, true, 0)]
    [InlineData(0, false, 1)]
    [InlineData(7, true, 7)]
    [InlineData(7, false, 7)]
    public void The_loop_goes_on_at_once_only_after_a_step_that_read_something(int due, bool hasRead, int expected) =>
        LgThinQPlugin.NextWait(TimeSpan.FromSeconds(due), hasRead).Should().Be(TimeSpan.FromSeconds(expected));

    [Fact]
    public async Task An_appliance_that_reports_while_lg_still_calls_it_offline_is_read_again_within_minutes()
    {
        await using var rig = Patient("washer", "hood");
        rig.Appliance.Connected = false;
        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Signal.UntilAsync(() => rig.Sink.AvailabilityChanges.Count == 1 && rig.Cloud.Push.ConnectedClient is not null, "the washer offline");
        await HangOnStateAsync(rig, rig.Appliance);
        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse("""{"timer":{"remainMinute":44}}""")!);
        await rig.Signal.UntilAsync(() => rig.Cloud.Push.Acknowledged == 1, "the report taken");
        answer.SetResult();
        await rig.Signal.UntilAsync(() => rig.Sink.AvailabilityChanges.Count == 2, "the answer that is behind");
        rig.Appliance.Connected = true;

        await rig.PassAsync(TimeSpan.FromMinutes(2), () => rig.Sink.CanonicalStateChanges.Any(change => change.DeviceSourceId == rig.Source), "the washer again");
    }

    [Fact]
    public async Task A_report_during_the_first_reading_is_kept()
    {
        await using var rig = Patient("washer", "hood");
        var hood = rig.Cloud.Appliances[1];
        rig.Cloud.Delay = call => IsStateOf(call, hood) ? answer.Task : Task.CompletedTask;
        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Signal.UntilAsync(() => rig.CallsTo($"/devices/{hood.Id}/state") == 1 && rig.Cloud.Push.ConnectedClient is not null, "the first reading of the hood");

        await rig.Cloud.ReportAsync(hood, JsonNode.Parse("""{"ventilation":{"fanSpeed":4}}""")!);
        await rig.Signal.UntilAsync(() => rig.Cloud.Push.Acknowledged == 1, "the report taken");
        answer.SetResult();

        await rig.Signal.UntilAsync(() => rig.Sink.CanonicalStateChanges.Any(change => change.State is FanDevice), "the hood");
        rig.Sink.CanonicalStateChanges.Select(change => change.State).OfType<FanDevice>().Should().OnlyContain(fan => fan.Percent == 80);
    }

    [Fact]
    public async Task An_outage_during_a_reading_leaves_the_reading_due()
    {
        await using var rig = new Rig("hood");
        await rig.StartAsync();
        rig.Appliance.State["ventilation"]!["fanSpeed"] = 5;
        rig.Cloud.Delay = call => IsStateOf(call, rig.Appliance) ? Task.FromException(new HttpRequestException("gone")) : Task.CompletedTask;
        await rig.PassAsync(OneRefresh, () => rig.Health.Status == PluginHealthStatus.Degraded, "the outage");

        rig.Cloud.Delay = _ => Task.CompletedTask;
        await rig.PassAsync(TimeSpan.FromMinutes(2), () => rig.State<FanDevice>().Percent == 100, "the reading after the outage");
    }

    [Fact]
    public async Task A_resync_during_a_command_keeps_the_reading_after_it()
    {
        await using var rig = Patient("hood");
        rig.Cloud.PublishesReports = false;
        await rig.StartAsync();
        rig.Cloud.Delay = call => call.Method == "POST" ? answer.Task : Task.CompletedTask;
        var command = rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));
        await rig.Signal.UntilAsync(() => rig.Cloud.Controls().Count == 1, "the command on its way");
        var described = rig.Sink.Discovered.Count;
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.Signal.UntilAsync(() => rig.CallsTo("/devices/energy/") >= 2, "the profile read again");

        answer.SetResult();
        await command;

        await rig.UntilStateAsync<FanDevice>(state => state.Percent == 100, "the reading after the command");
        await rig.Signal.UntilAsync(() => rig.Sink.Discovered.Count > described, "the devices described again");
    }

    [Fact]
    public async Task A_lease_lost_during_a_slow_round_ends_the_round()
    {
        await using var rig = new Rig("washer", "hood", "dehumidifier");
        await rig.StartAsync();
        var later = rig.Cloud.Appliances.Skip(1).ToList();
        var reads = later.Sum(appliance => rig.CallsTo($"/devices/{appliance.Id}/state"));
        rig.Cloud.Delay = call =>
        {
            if (IsStateOf(call, rig.Appliance))
            {
                rig.Clock.Advance(TimeSpan.FromMinutes(1));
                rig.Ownership.Grant = false;
            }

            return Task.CompletedTask;
        };

        await rig.PassAsync(OneRefresh, () => rig.Ownership.Released == 1, "the lease given up");

        later.Sum(appliance => rig.CallsTo($"/devices/{appliance.Id}/state")).Should().Be(reads);
        rig.Sink.AvailabilityChanges.Should().BeEmpty();
        rig.Health.Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task An_event_renewal_that_fails_is_named_in_the_health_until_it_works()
    {
        await using var rig = new Rig("washer", "hood");
        await rig.StartAsync();
        rig.Cloud.ErrorFor = call => call.Path.StartsWith($"/event/{rig.Appliance.Id}", StringComparison.Ordinal) ? "2214" : null;

        await rig.PassAsync(TimeSpan.FromHours(12.1), () => rig.Health.Status == PluginHealthStatus.Degraded, "the failed renewal in the health");
        rig.Health.Message.Should().Contain(rig.Appliance.Alias).And.Contain("event subscription").And.NotContain(rig.Cloud.Appliances[1].Alias);

        rig.Cloud.ErrorFor = _ => null;
        await rig.PassAsync(TimeSpan.FromHours(1.1), () => rig.Health.Status == PluginHealthStatus.Healthy, "a healthy instance");
    }
}
