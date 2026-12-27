using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Tests;

public sealed class SavedAlarmTests
{
    private const string TooWarm = "Refrigeration.FridgeFreezer.Event.TemperatureAlarmFreezer";
    private const string Present = "BSH.Common.EnumType.EventPresentState.Present";
    private const string Off = "BSH.Common.EnumType.EventPresentState.Off";
    private const string Confirmed = "BSH.Common.EnumType.EventPresentState.Confirmed";

    private static string? Error(Rig rig) => rig.Latest<ApplianceDevice>(rig.Id("FridgeFreezer"))!.Error;

    private static (string, string) Key(Rig rig) => (rig.InstanceId.ToString("N"), SavedEvents.SettingKey);

    private static string Saved(Rig rig) => rig.Settings.Values[Key(rig)].GetRawText();

    private static async Task ReportAsync(Rig rig, string level)
    {
        await rig.ApplianceAfterAsync("FridgeFreezer", "EVENT", (TooWarm, level));
        await Awaiting.Eventually(() => Saved(rig).Contains(TooWarm) && Saved(rig).Contains(level), "the alarm to be saved");
    }

    private static IEnumerable<string?> ErrorsShown(Rig rig) => rig.Events.CanonicalStateChanges
        .Select(change => change.State).OfType<ApplianceDevice>().Select(appliance => appliance.Error);

    private static async Task StandByAsync(Rig rig, SwitchableOwnership ownership)
    {
        ownership.Revoke();
        await Awaiting.Eventually(() => rig.Plugin.GetHealth().Message!.Contains("Another replica"), "the standby");
    }

    [Fact]
    public async Task A_new_holder_never_shows_an_appliance_without_its_alarm()
    {
        var (first, second) = (new SwitchableOwnership(grants: true), new SwitchableOwnership(grants: false));
        await using var one = await Rig.StartAsync(["FridgeFreezer"], ownership: first);
        await using var two = await one.AddReplicaAsync(second);
        await ReportAsync(one, Present);

        await StandByAsync(one, first);
        second.Grant();
        await two.ConnectedAsync();

        ErrorsShown(two).Should().NotBeEmpty().And.NotContainNulls();
    }

    [Theory]
    [InlineData(Off)]
    [InlineData(Confirmed)]
    public async Task An_alarm_survives_a_restart_until_the_appliance_ends_it(string ended)
    {
        await using var rig = await Rig.StartAsync(["FridgeFreezer"]);
        await ReportAsync(rig, Present);
        var shown = ErrorsShown(rig).Count();
        await rig.RestartAsync();
        await rig.ConnectedAsync();
        ErrorsShown(rig).Skip(shown).Should().NotBeEmpty().And.NotContainNulls();

        await ReportAsync(rig, ended);
        await rig.RestartAsync();
        await rig.ConnectedAsync();

        Error(rig).Should().BeNull();
    }

    [Theory]
    [InlineData(Present, Off)]
    [InlineData(Off, Present)]
    public async Task A_replica_that_takes_the_lease_back_uses_what_the_other_one_heard(string before, string meanwhile)
    {
        var (first, second) = (new SwitchableOwnership(grants: true), new SwitchableOwnership(grants: false));
        await using var one = await Rig.StartAsync(["FridgeFreezer"], ownership: first);
        await using var two = await one.AddReplicaAsync(second);
        await ReportAsync(one, before);
        await StandByAsync(one, first);
        second.Grant();
        await two.ConnectedAsync();
        await ReportAsync(two, meanwhile);
        await StandByAsync(two, second);
        var shown = ErrorsShown(one).Count();

        first.Grant();
        await one.ConnectedAsync();

        ErrorsShown(one).Skip(shown).Should().NotBeEmpty().And.OnlyContain(error => error == null == (meanwhile == Off));
    }

    [Fact]
    public async Task A_replica_that_lost_the_lease_does_not_write_its_alarms()
    {
        var ownership = new SwitchableOwnership(grants: true);
        await using var rig = await Rig.StartAsync(["FridgeFreezer"], ownership: ownership);
        rig.Settings.RefuseValues = true;
        await rig.ApplianceAfterAsync("FridgeFreezer", "EVENT", (TooWarm, Present));
        await rig.Until(() => rig.Plugin.GetHealth().Message!.Contains("alarms of the appliances could not be saved"), "the failed save");
        var saved = Saved(rig);

        ownership.Lose();
        rig.Settings.RefuseValues = false;
        await rig.Until(() => rig.Plugin.GetHealth().Message!.Contains("Another replica"), "the standby");

        Saved(rig).Should().Be(saved);
    }

    [Fact]
    public async Task A_replica_that_does_not_know_that_it_was_replaced_does_not_write_its_alarms()
    {
        await using var one = await Rig.StartAsync(["FridgeFreezer"], ownership: new SwitchableOwnership(grants: true));
        await using var two = await one.AddReplicaAsync(new SwitchableOwnership(grants: true));
        await two.ConnectedAsync();
        var holder = one.Settings.Values[Key(one)].GetProperty("holder").GetGuid();

        await ReportAsync(two, Present);
        await Awaiting.Eventually(() => one.Logger.Lines.Any(line => line.Contains("taken over")), "the refused write");

        one.Settings.Values[Key(one)].GetProperty("holder").GetGuid().Should().Be(holder);
    }

    [Fact]
    public async Task An_alarm_that_could_not_be_saved_is_saved_later()
    {
        await using var rig = await Rig.StartAsync(["FridgeFreezer"]);
        rig.Settings.RefuseValues = true;
        await rig.ApplianceAfterAsync("FridgeFreezer", "EVENT", (TooWarm, Present));
        await rig.Until(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the failed save");

        rig.Settings.RefuseValues = false;

        await rig.Until(() => Saved(rig).Contains(TooWarm), "the alarm to be saved");
        await rig.ConnectedAsync();
    }

    [Fact]
    public async Task An_appliance_that_leaves_takes_its_saved_alarms_with_it()
    {
        await using var rig = await Rig.StartAsync(["FridgeFreezer"]);
        await ReportAsync(rig, Present);

        await rig.Simulator.SendAsync("FridgeFreezer", "DEPAIRED");

        await Awaiting.Eventually(() => !Saved(rig).Contains(rig.Id("FridgeFreezer")), "the alarm to be dropped");
    }

    [Fact]
    public async Task Another_account_neither_shows_nor_keeps_the_alarms_of_the_one_before()
    {
        await using var rig = await Rig.StartAsync(["FridgeFreezer", "Washer"]);
        await ReportAsync(rig, Present);
        var id = rig.Id("FridgeFreezer");
        var declared = rig.Events.Discovered.Count(device => device.SourceId == id);
        rig.Simulator.Appliances.RemoveAll(appliance => (string?)appliance["haId"] == id);

        await rig.RestartAsync();
        await rig.ConnectedAsync();
        for (var minute = 0; minute < 8 * 60 && Saved(rig).Contains(id); minute++)
        {
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            await rig.ApplianceAfterAsync("Washer", "NOTIFY");
        }

        await rig.Until(() => !Saved(rig).Contains(id), "the alarm to be dropped");
        rig.Events.Discovered.Count(device => device.SourceId == id).Should().Be(declared);
        rig.Latest<ApplianceDevice>(rig.Id("Washer"))!.Error.Should().BeNull();
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("{}")]
    [InlineData("""{"holder":"not an id","appliances":{}}""")]
    public async Task Damaged_alarms_are_named_in_the_health_and_the_appliances_still_work(string damaged)
    {
        await using var rig = await Rig.StartAsync(
            ["FridgeFreezer"], rig => rig.Settings.Values[Key(rig)] = JsonDocument.Parse(damaged).RootElement, connect: false);

        await rig.Until(() => rig.ReportedOnline(rig.Id("FridgeFreezer")) == true, "the appliance");

        rig.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.Degraded && health.Message!.Contains("does not mean that all is well"));
        await ReportAsync(rig, Present);
    }

    [Fact]
    public async Task While_the_alarms_cannot_be_read_nothing_is_published()
    {
        await using var rig = await Rig.StartAsync(["FridgeFreezer"], rig => rig.Settings.RefuseValues = true, connect: false);
        await Awaiting.Eventually(() => rig.Plugin.GetHealth().Message!.Contains("saved alarms"), "the failure");
        rig.Events.Discovered.Should().BeEmpty();
        rig.Events.CanonicalStateChanges.Should().BeEmpty();

        rig.Settings.RefuseValues = false;

        await rig.ConnectedAsync();
    }
}
