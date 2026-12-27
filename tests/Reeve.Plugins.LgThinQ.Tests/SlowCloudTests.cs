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
