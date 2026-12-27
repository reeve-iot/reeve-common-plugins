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
    public async Task An_appliance_taken_out_of_the_account_while_the_stream_was_down_is_removed()
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"]);
        var id = rig.Id("Dryer");
        rig.Simulator.Appliances.RemoveAt(1);

        rig.Simulator.CutStreams();

        await rig.Until(() => rig.Events.Removed.Contains(id), "the removal");
        rig.Events.Removed.Should().NotContain(rig.Id("Washer"));
    }

    [Fact]
    public async Task An_appliance_that_is_only_missing_from_the_list_is_unavailable_and_stays()
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"]);
        rig.Simulator.Unlisted.Add("Dryer");

        rig.Simulator.CutStreams();

        await rig.Until(() => rig.ReportedOnline(rig.Id("Dryer")) == false, "the dryer to be unavailable");
        rig.Events.Removed.Should().BeEmpty();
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
