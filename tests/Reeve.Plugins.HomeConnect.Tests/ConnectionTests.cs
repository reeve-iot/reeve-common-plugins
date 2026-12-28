using System.Net;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Tests;

public sealed class ConnectionTests
{
    [Fact]
    public async Task One_stream_serves_every_appliance_and_nothing_is_polled()
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"]);
        var requests = rig.Simulator.Received.Count;

        await PassQuietlyAsync(rig, minutes: 30);

        rig.Simulator.StreamsOpened.Should().Be(1);
        rig.Simulator.Received.Should().HaveCount(requests);
    }

    [Fact]
    public async Task A_cut_stream_is_opened_again_and_the_appliances_are_read_again_without_going_offline()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        rig.Simulator.SetStatus("Washer", "BSH.Common.Status.OperationState", "BSH.Common.EnumType.OperationState.Run");
        await PassQuietlyAsync(rig, minutes: 11);

        rig.Simulator.CutStreams();
        await rig.Until(() => rig.Latest<ApplianceDevice>(rig.Id("Washer"))!.OperationalState == "running", "the new state");

        rig.Simulator.StreamsOpened.Should().Be(2);
        rig.Events.AvailabilityChanges.Should().NotContain(change => !change.Online);
    }

    private static async Task PassQuietlyAsync(Rig rig, int minutes)
    {
        for (var minute = 0; minute < minutes; minute++)
        {
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            await rig.ApplianceAfterAsync("Washer", "NOTIFY");
        }
    }

    [Fact]
    public async Task A_silent_stream_is_given_up()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);

        rig.Clock.Advance(Protocol.HomeConnectEventStream.SilenceLimit + TimeSpan.FromSeconds(1));

        await rig.Until(() => rig.Simulator.StreamsOpened == 2, "a second stream");
    }

    [Fact]
    public async Task While_Home_Connect_is_away_the_appliances_are_unavailable_and_the_health_says_why()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        rig.Simulator.Fail = _ => new SimulatedError(503, "503", "Service unavailable");

        rig.Simulator.CutStreams();
        await rig.Until(() => rig.ReportedOnline(rig.Id("Washer")) == false, "the washer to be unavailable");
        rig.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.Degraded && health.Message!.Contains("Service unavailable"));

        rig.Simulator.Fail = _ => null;
        await rig.Until(() => rig.ReportedOnline(rig.Id("Washer")) == true, "the washer to come back");
        await rig.ConnectedAsync();
    }

    [Fact]
    public void The_pauses_between_attempts_double_up_to_an_hour()
        => Enumerable.Range(0, 12).Select(failures => HomeConnectPlugin.ReconnectDelay(failures).TotalSeconds)
            .Should().Equal(10, 20, 40, 80, 160, 320, 640, 1280, 2560, 3600, 3600, 3600);

    [Fact]
    public async Task An_appliance_that_is_offline_at_the_start_appears_when_it_connects()
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"], rig => rig.Simulator.Appliances[1]["connected"] = false);
        var id = rig.Id("Dryer");
        rig.Events.Discovered.Should().NotContain(device => device.SourceId == id);
        rig.Simulator.Received.Should().NotContain(request => request.Path.Contains(id));
        rig.Plugin.GetHealth().Message.Should().Contain("1 offline").And.Contain("when they first connect");

        rig.Simulator.Appliances[1]["connected"] = true;
        await rig.Simulator.SendAsync("Dryer", "CONNECTED");

        await rig.Until(() => rig.Latest<ApplianceDevice>(id) is { Online: true }, "the dryer to appear");
    }

    [Fact]
    public async Task A_disconnected_appliance_is_unavailable_until_it_reports_again()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        var id = rig.Id("Washer");

        await rig.GoesOfflineAsync("Washer");
        await rig.Simulator.SendAsync("Washer", "STATUS", ("BSH.Common.Status.LocalControlActive", true));

        await rig.Until(() => rig.ReportedOnline(id) == true, "the washer to be back");
        rig.Latest<ApplianceDevice>(id)!.Property("BSH.Common.Status.LocalControlActive").Should().Be("true");
    }

    [Fact]
    public async Task An_appliance_taken_out_of_the_account_is_removed_with_its_lights_and_doors()
    {
        await using var rig = await Rig.StartAsync(["Dishwasher"]);
        var known = rig.Events.Discovered.Select(device => device.SourceId).Distinct().ToList();

        await rig.Simulator.SendAsync("Dishwasher", "DEPAIRED");

        await Awaiting.Eventually(() => rig.Events.Removed.Count == known.Count, "the removal");
        rig.Events.Removed.Should().BeEquivalentTo(known);
    }

    [Fact]
    public async Task An_appliance_that_keeps_reconnecting_is_read_eight_times_an_hour()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        var id = rig.Id("Washer");

        for (var turn = 0; turn < 8; turn++)
        {
            await rig.GoesOfflineAsync("Washer");
            await rig.Simulator.SendAsync("Washer", "CONNECTED");
            await rig.Until(() => rig.ReportedOnline(id) == true, "the washer to be back");
        }

        await rig.GoesOfflineAsync("Washer");
        await rig.Simulator.SendAsync("Washer", "CONNECTED");
        await Awaiting.Eventually(
            () => rig.Logger.Lines.Any(line => line.Contains("connected to Home Connect more than")), "the limit");

        rig.Simulator.Count("GET", $"/api/homeappliances/{id}/settings").Should().Be(1 + 8);
    }

    [Fact]
    public async Task A_rate_limit_during_the_first_read_is_waited_for()
    {
        var refused = false;
        await using var rig = await Rig.StartAsync(["Washer"], rig => rig.Simulator.Fail = request =>
        {
            if (refused || !request.Path.EndsWith("/status", StringComparison.Ordinal))
            {
                return null;
            }

            refused = true;
            return new SimulatedError(429, "429", "50 calls in 1 minute", RetryAfter: 30);
        }, connect: false);
        await Awaiting.Eventually(() => refused, "the refusal");
        var started = rig.Clock.GetUtcNow();

        await rig.ConnectedAsync();

        (rig.Clock.GetUtcNow() - started).Should().BeGreaterThan(TimeSpan.FromSeconds(29));
    }

    [Fact]
    public async Task A_replica_without_the_lease_opens_nothing_forwards_commands_and_takes_over()
    {
        var ownership = new SwitchableOwnership(grants: false);
        await using var rig = await Rig.StartAsync(["Washer"], ownership: ownership, connect: false);
        await Awaiting.Eventually(() => rig.Plugin.GetHealth().Message!.Contains("Another replica"), "the standby");

        await rig.SendAsync(rig.Id("Washer"), DeviceType.Appliance, DeviceCommandValue.Enum("appliance.command", "stop"));

        ownership.Forwarded.Should().Equal(rig.Id("Washer"));
        rig.Simulator.Received.Should().BeEmpty();
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);

        ownership.Grant();
        await rig.ConnectedAsync();
        ownership.Revoke();
        await Awaiting.Eventually(() => rig.Simulator.StreamsOpen == 0, "the stream to close");
        rig.Events.AvailabilityChanges.Should().NotContain(change => !change.Online, "the new holder publishes the devices");
    }

    [Fact]
    public async Task A_resync_soon_after_a_read_publishes_again_without_a_request()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        var (requests, declared) = (rig.Simulator.Received.Count, rig.Events.Discovered.Count);

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        rig.Simulator.Received.Should().HaveCount(requests);
        rig.Events.Discovered.Count.Should().BeGreaterThan(declared);
    }

    [Fact]
    public async Task A_resync_long_after_a_read_reads_every_appliance_again()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        await PassQuietlyAsync(rig, minutes: 16);
        rig.Simulator.SetStatus("Washer", "BSH.Common.Status.OperationState", "BSH.Common.EnumType.OperationState.Run");

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await rig.Until(() => rig.Latest<ApplianceDevice>(rig.Id("Washer"))!.OperationalState == "running", "the new state");
        rig.Simulator.StreamsOpened.Should().Be(1);
    }

    [Fact]
    public async Task An_appliance_taken_out_of_the_account_while_the_stream_was_down_is_removed_after_some_hours()
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"]);
        var id = rig.Id("Dryer");
        rig.Simulator.Appliances.RemoveAt(1);
        rig.Simulator.CutStreams();
        await rig.Until(() => rig.ReportedOnline(id) == false, "the dryer to be unavailable");
        await PassQuietlyAsync(rig, minutes: 5 * 60);
        rig.Events.Removed.Should().BeEmpty();

        await PassQuietlyAsync(rig, minutes: 2 * 60 + 30);

        await rig.Until(() => rig.Events.Removed.Contains(id), "the removal");
        rig.Events.Removed.Should().NotContain(rig.Id("Washer"));
        rig.Simulator.Count("GET", "/api/homeappliances").Should().BeLessThan(25);
    }

    [Fact]
    public async Task An_appliance_that_comes_back_to_the_list_is_read_again_and_the_others_are_not()
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"]);
        var id = rig.Id("Dryer");
        rig.Simulator.Unlisted.Add("Dryer");
        rig.Simulator.CutStreams();
        await rig.Until(() => rig.ReportedOnline(id) == false, "the dryer to be unavailable");
        await rig.ConnectedAsync();
        rig.Plugin.GetHealth().Message.Should().Contain("1 missing from the list");
        var washer = rig.Simulator.Count("GET", $"/api/homeappliances/{rig.Id("Washer")}/settings");

        rig.Simulator.Unlisted.Clear();

        await rig.Until(() => rig.ReportedOnline(id) == true, "the dryer to be back");
        rig.Simulator.Count("GET", $"/api/homeappliances/{rig.Id("Washer")}/settings").Should().Be(washer);
        rig.Events.Removed.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_empty_or_malformed_list_removes_nothing_and_the_appliances_come_back(bool malformed)
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"]);
        var ids = new[] { rig.Id("Washer"), rig.Id("Dryer") };
        rig.Simulator.ListIsMalformed = malformed;
        rig.Simulator.Unlisted.UnionWith(["Washer", "Dryer"]);
        rig.Simulator.Fail = request => ids.Any(request.Path.Contains) ? new SimulatedError(404, "404", "Not found") : null;
        rig.Simulator.CutStreams();
        await rig.Until(() => ids.All(id => rig.ReportedOnline(id) == false), "the appliances to be unavailable");

        rig.Simulator.ListIsMalformed = false;
        rig.Simulator.Unlisted.Clear();
        rig.Simulator.Fail = _ => null;

        await rig.Until(() => ids.All(id => rig.ReportedOnline(id) == true), "the appliances to be back");
        rig.Events.Removed.Should().BeEmpty();
    }

    [Fact]
    public async Task Empty_lists_do_not_complete_a_removal()
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"]);
        rig.Simulator.Unlisted.Add("Dryer");
        rig.Simulator.CutStreams();
        await rig.Until(() => rig.ReportedOnline(rig.Id("Dryer")) == false, "the dryer to be unavailable");
        await rig.ConnectedAsync();
        rig.Simulator.Unlisted.Add("Washer");

        await PassQuietlyAsync(rig, minutes: 8 * 60);

        rig.Events.Removed.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/settings")]
    [InlineData("/status")]
    [InlineData("/programs")]
    [InlineData("/commands")]
    public async Task A_known_part_that_is_refused_once_is_read_again(string part)
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        var id = rig.Id("Washer");
        var before = rig.Latest<ApplianceDevice>(id)!;
        await rig.GoesOfflineAsync("Washer");
        var refused = 0;
        rig.Simulator.Fail = request => request.Path == $"/api/homeappliances/{id}{part}" && Interlocked.Increment(ref refused) == 1
            ? new SimulatedError(409, "SDK.Error.Busy", "Not now") : null;
        await rig.Simulator.SendAsync("Washer", "CONNECTED");
        await rig.Until(() => rig.ReportedOnline(id) == true, "the washer to be back");
        rig.Plugin.GetHealth().Message.Should().Contain("1 being read");

        await rig.ConnectedAsync();

        refused.Should().Be(2);
        rig.Latest<ApplianceDevice>(id).Should().Match<ApplianceDevice>(washer =>
            washer.IsOn == before.IsOn && washer.OperationalState == before.OperationalState && washer.Mode == before.Mode);
    }

    [Fact]
    public async Task A_part_that_stays_refused_is_asked_for_a_few_times_and_alone()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        var root = $"/api/homeappliances/{rig.Id("Washer")}";
        rig.Simulator.Fail = request => request.Path == $"{root}/settings" ? new SimulatedError(403, "403", "Forbidden") : null;
        await rig.GoesOfflineAsync("Washer");
        await rig.Simulator.SendAsync("Washer", "CONNECTED");
        await rig.Until(() => rig.ReportedOnline(rig.Id("Washer")) == true, "the washer to be back");

        await PassQuietlyAsync(rig, minutes: 24 * 60);

        rig.Simulator.Count("GET", $"{root}/settings").Should().Be(1 + 1 + 3);
        rig.Simulator.Count("GET", $"{root}/status").Should().Be(2);
        rig.Plugin.GetHealth().Message.Should().Contain("refuses part of the data of 1");
    }

    [Fact]
    public async Task What_an_appliance_reports_while_a_refused_part_is_read_again_is_kept()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        var id = rig.Id("Washer");
        await rig.GoesOfflineAsync("Washer");
        rig.Simulator.Fail = request => request.Path.EndsWith("/settings", StringComparison.Ordinal) ? new SimulatedError(403, "403", "Forbidden") : null;
        await rig.Simulator.SendAsync("Washer", "CONNECTED");
        await rig.Until(() => rig.ReportedOnline(id) == true, "the washer to be back");
        rig.Simulator.Fail = request => request.Path.EndsWith("/settings", StringComparison.Ordinal) ? new SimulatedError(429, "429", "limit", RetryAfter: 60) : null;
        await rig.Until(() => rig.Simulator.Count("GET", $"/api/homeappliances/{id}/settings") == 3, "the waiting read");
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        await rig.ApplianceAfterAsync("Washer", "NOTIFY", ("BSH.Common.Root.SelectedProgram", "LaundryCare.Washer.Program.Wool"));
        await rig.ApplianceAfterAsync("Washer", "STATUS", ("BSH.Common.Status.LocalControlActive", true));
        rig.Simulator.Fail = _ => null;

        await rig.ConnectedAsync();

        var state = rig.Latest<ApplianceDevice>(id)!;
        state.IsOn.Should().NotBeNull();
        state.Property("BSH.Common.Root.SelectedProgram").Should().Be("wool");
        state.Property("BSH.Common.Status.LocalControlActive").Should().Be("true");
    }

    [Fact]
    public async Task A_part_the_appliance_never_had_is_not_asked_for_again()
    {
        await using var rig = await Rig.StartAsync(["Washer"], rig => rig.Simulator.Commands.Clear());

        for (var minute = 0; minute < 10; minute++)
        {
            await PassQuietlyAsync(rig, minutes: 1);
        }

        rig.Simulator.Count("GET", $"/api/homeappliances/{rig.Id("Washer")}/commands").Should().Be(1);
    }

    [Fact]
    public async Task A_fault_about_an_appliance_that_left_does_not_stop_the_reading_of_the_others()
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"]);
        var id = rig.Id("Dryer");
        rig.Simulator.Unlisted.Add("Dryer");
        rig.Simulator.Fail = request => request.Path.Contains(id)
            ? new SimulatedError(500, "500", "Could not validate permissions to access HomeAppliance") : null;
        rig.Simulator.SetStatus("Washer", "BSH.Common.Status.OperationState", "BSH.Common.EnumType.OperationState.Run");

        rig.Simulator.CutStreams();

        await rig.Until(() => rig.Latest<ApplianceDevice>(rig.Id("Washer"))!.OperationalState == "running", "the washer to be read");
        rig.Simulator.StreamsOpened.Should().Be(2);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task An_appliance_that_leaves_while_the_list_is_under_way_does_not_come_back()
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"]);
        var id = rig.Id("Dryer");
        rig.Simulator.Fail = request =>
        {
            if (request.Path == "/api/homeappliances")
            {
                rig.Simulator.SendAsync("Dryer", "DEPAIRED").GetAwaiter().GetResult();
                Awaiting.Eventually(() => rig.Events.Removed.Contains(id), "the removal").GetAwaiter().GetResult();
            }

            return null;
        };
        var declared = rig.Events.Discovered.Count(device => device.SourceId == id);

        rig.Simulator.CutStreams();
        await rig.StreamOpenAsync(count: 2);
        await rig.Until(() => rig.Events.Removed.Contains(id), "the removal");
        await rig.ConnectedAsync();

        rig.Plugin.GetHealth().Message.Should().Contain("1 appliance(s)");
        rig.Events.Discovered.Count(device => device.SourceId == id).Should().Be(declared);
    }

    [Fact]
    public async Task A_replica_that_takes_the_lease_back_shows_nothing_from_before()
    {
        const string operation = "BSH.Common.Status.OperationState";
        var ownership = new SwitchableOwnership(grants: true);
        await using var rig = await Rig.StartAsync(
            ["Washer"], rig => rig.Simulator.SetStatus("Washer", operation, "BSH.Common.EnumType.OperationState.Run"), ownership);
        ownership.Revoke();
        await Awaiting.Eventually(() => rig.Plugin.GetHealth().Message!.Contains("Another replica"), "the standby");
        int StatesOfWasher() => rig.Events.CanonicalStateChanges.Count(change => change.DeviceSourceId == rig.Id("Washer"));
        var before = StatesOfWasher();
        rig.Simulator.SetStatus("Washer", operation, "BSH.Common.EnumType.OperationState.Ready");
        rig.Simulator.Fail = request => request.Path == "/api/homeappliances" ? new SimulatedError(429, "429", "limit", RetryAfter: 90) : null;

        ownership.Grant();
        await rig.Until(() => rig.Plugin.GetHealth().Message!.Contains("read") && rig.Simulator.StreamsOpen == 1, "the lease");
        await rig.Simulator.SendAsync("Washer", "NOTIFY", ("BSH.Common.Setting.ChildLock", true));
        rig.Simulator.Fail = _ => null;
        await rig.Until(() => StatesOfWasher() > before, "a state");

        rig.Events.CanonicalStateChanges.Where(change => change.DeviceSourceId == rig.Id("Washer")).Skip(before).Select(change => change.State.Property(operation))
            .Should().AllBe("ready");
    }

    [Fact]
    public async Task Stopping_closes_the_stream()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);

        await rig.Plugin.StopAsync(CancellationToken.None);

        await Awaiting.Eventually(() => rig.Simulator.StreamsOpen == 0, "the stream to close");
    }

    [Fact]
    public async Task The_requests_go_to_the_host_of_the_region()
    {
        await using var rig = await Rig.StartAsync(["Washer"], rig => rig.SavedConfig[HomeConnectSettings.RegionKey] = "china");

        rig.Simulator.Received.Should().OnlyContain(request => request.Host == "api.home-connect.cn");
    }
}
