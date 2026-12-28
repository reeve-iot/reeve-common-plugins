using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.HomeConnect.Devices;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect.Tests;

public sealed class AlarmTests
{
    private const string TooWarm = "Refrigeration.FridgeFreezer.Event.TemperatureAlarmFreezer";
    private const string Present = "BSH.Common.EnumType.EventPresentState.Present";
    private const string Off = "BSH.Common.EnumType.EventPresentState.Off";
    private const string OperationState = "BSH.Common.Status.OperationState";

    private static string? Error(Rig rig) => rig.Latest<ApplianceDevice>(rig.Id("FridgeFreezer"))!.Error;

    private static int TimesRead(Rig rig) => rig.Simulator.Count("GET", $"/api/homeappliances/{rig.Id("FridgeFreezer")}/settings");

    private static async Task<Rig> WithAlarmAsync()
    {
        var rig = await Rig.StartAsync(["FridgeFreezer"]);
        (await rig.ApplianceAfterAsync("FridgeFreezer", "EVENT", (TooWarm, Present))).Error.Should().NotBeNull();
        return rig;
    }

    [Fact]
    public async Task An_alarm_stays_when_the_appliance_is_read_again_after_a_lost_connection()
    {
        await using var rig = await WithAlarmAsync();

        rig.Simulator.CutStreams();
        await rig.Until(() => TimesRead(rig) == 2, "the second read");
        await rig.ConnectedAsync();

        Error(rig).Should().NotBeNull();
        (await rig.ApplianceAfterAsync("FridgeFreezer", "EVENT", (TooWarm, Off))).Error.Should().BeNull();
    }

    [Fact]
    public async Task An_alarm_stays_when_a_resync_reads_the_appliance_again()
    {
        await using var rig = await WithAlarmAsync();
        for (var minute = 0; minute < 16; minute++)
        {
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            await rig.ApplianceAfterAsync("FridgeFreezer", "NOTIFY");
        }

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.Until(() => TimesRead(rig) == 2, "the second read");
        await rig.ConnectedAsync();

        Error(rig).Should().NotBeNull();
    }

    [Fact]
    public async Task An_alarm_stays_when_the_appliance_was_offline()
    {
        await using var rig = await WithAlarmAsync();
        await rig.GoesOfflineAsync("FridgeFreezer");

        await rig.Simulator.SendAsync("FridgeFreezer", "CONNECTED");
        await rig.Until(() => rig.ReportedOnline(rig.Id("FridgeFreezer")) == true, "the appliance to be back");

        Error(rig).Should().NotBeNull();
    }

    [Fact]
    public async Task An_alarm_reported_while_the_read_waits_is_still_there_afterwards()
    {
        await using var rig = await Rig.StartAsync(["FridgeFreezer"]);
        rig.Simulator.Fail = request => request.Path == "/api/homeappliances"
            ? new SimulatedError(429, "429", "50 calls in 1 minute", RetryAfter: 60) : null;
        rig.Simulator.CutStreams();
        await rig.StreamOpenAsync(count: 2);
        (await rig.ApplianceAfterAsync("FridgeFreezer", "EVENT", (TooWarm, Present))).Error.Should().NotBeNull();
        rig.Simulator.Fail = _ => null;

        await rig.Until(() => TimesRead(rig) == 2, "the second read");
        await rig.ConnectedAsync();

        Error(rig).Should().NotBeNull();
    }

    [Fact]
    public async Task An_alarm_reported_between_the_list_and_the_first_read_is_shown_after_it()
    {
        await using var rig = await Rig.StartAsync(["FridgeFreezer"], rig => rig.Simulator.Fail = request =>
            request.Path.EndsWith("/settings", StringComparison.Ordinal)
                ? new SimulatedError(429, "429", "50 calls in 1 minute", RetryAfter: 60) : null, connect: false);
        await rig.Until(() => TimesRead(rig) == 1, "the refused read");
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await rig.Simulator.SendAsync("FridgeFreezer", "EVENT", (TooWarm, Present));
        await Awaiting.Eventually(
            () => rig.Settings.Values[(rig.InstanceId.ToString("N"), SavedAppliances.SettingKey)].GetRawText().Contains(TooWarm), "the alarm");
        rig.Simulator.Fail = _ => null;

        await rig.ConnectedAsync();

        Error(rig).Should().NotBeNull();
    }

    [Fact]
    public async Task An_alarm_reported_before_the_very_first_read_is_shown_after_it()
    {
        await using var rig = await Rig.StartAsync(["FridgeFreezer"], rig => rig.Simulator.Fail = request =>
            request.Path == "/api/homeappliances" ? new SimulatedError(429, "429", "50 calls in 1 minute", RetryAfter: 60) : null, connect: false);
        await rig.StreamOpenAsync(count: 1);
        await Awaiting.Eventually(() => rig.Plugin.GetHealth().Message!.Contains("being read"), "the wait");
        await rig.Simulator.SendAsync("FridgeFreezer", "EVENT", (TooWarm, Present));
        await Awaiting.Eventually(
            () => rig.Settings.Values[(rig.InstanceId.ToString("N"), SavedAppliances.SettingKey)].GetRawText().Contains(TooWarm), "the alarm");
        rig.Simulator.Fail = _ => null;

        await rig.ConnectedAsync();

        Error(rig).Should().NotBeNull();
        rig.Events.CanonicalStateChanges.Select(change => change.State).OfType<ApplianceDevice>()
            .Should().OnlyContain(appliance => appliance.Error != null);
    }

    [Fact]
    public void Of_the_events_heard_before_a_read_the_last_of_each_kind_is_kept()
    {
        var start = DateTimeOffset.UnixEpoch;
        var pending = new PendingRead(start);
        for (var second = 0; second < 10_000; second++)
        {
            pending.Hear(Status(second % 2 == 0 ? "Run" : "Pause"), start.AddSeconds(second));
            pending.Hear(new StreamEvent(StreamEventKind.Notify, "X-1", []), start.AddSeconds(second));
        }

        var known = new ApplianceSnapshot(new ApplianceInfo("X-1", "Washer", "Washer", "", "", true));

        pending.WithoutOldValues(known).OperationState.Should().Be("Pause");
        pending.EventsKept.Should().Be(1);

        static StreamEvent Status(string state) => new(StreamEventKind.Status, "X-1", [HomeConnectJson.TryParse(
            $$"""{"key":"{{OperationState}}","value":"BSH.Common.EnumType.OperationState.{{state}}"}""")]);
    }
}
