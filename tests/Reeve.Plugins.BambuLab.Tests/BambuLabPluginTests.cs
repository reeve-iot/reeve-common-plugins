using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.BambuLab.Canonical;
using Reeve.Plugins.BambuLab.Protocol;
using Reeve.Plugins.BambuLab.Tests.FakePrinter;

namespace Reeve.Plugins.BambuLab.Tests;

public sealed class BambuLabPluginTests
{
    private const string PrinterId = "bambu:00M00A000000000";
    private const string LightId = "bambu:00M00A000000000:chamber-light";
    private const string CameraId = "bambu:00M00A000000000:camera";

    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(40);

    private static BambuLabPlugin NewPlugin(
        FakeBambuPrinter printer, IPluginHostServices host, Action<Dictionary<string, string>>? change = null)
    {
        var settings = Fixture.Settings(printer);
        change?.Invoke(settings);
        return new BambuLabPlugin(Guid.NewGuid(), settings, host)
        {
            FollowerRetryInterval = Fast,
            LeaseProbeInterval = Fast,
            ReconnectBackoffMin = Fast,
            ReconnectBackoffMax = Fast * 2,
            FingerprintProbeInterval = Fast,
            MinPublishInterval = TimeSpan.Zero,
            VersionWait = TimeSpan.FromMilliseconds(300),
        };
    }

    private static async Task<BambuLabPlugin> StartedAsync(FakeBambuPrinter printer, FakePluginHostServices host)
    {
        var plugin = NewPlugin(printer, host);
        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the plugin is Healthy");
        return plugin;
    }

    [Fact]
    public async Task A_connected_printer_is_announced_with_all_its_devices_and_their_state()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);

        host.DeviceEventSink.Discovered.Select(d => d.SourceId).Should().BeEquivalentTo(
        [
            PrinterId,
            LightId,
            "bambu:00M00A000000000:fan:part-cooling",
            "bambu:00M00A000000000:fan:auxiliary",
            "bambu:00M00A000000000:fan:chamber",
            "bambu:00M00A000000000:ams:0",
            CameraId,
        ]);
        var state = host.DeviceEventSink.Latest<ApplianceDevice>(PrinterId)!;
        state.OperationalState.Should().Be(ApplianceOperationalStateTokens.Running);
        state.UnmappedProperties!.Single(p => p.Key == BambuKeys.Model).CurrentValue.Should().Be("X1C");
        host.DeviceEventSink.Latest<LightDevice>(LightId)!.IsOn.Should().BeTrue();
        host.DeviceEventSink.Availability(PrinterId).Should().BeTrue();
        host.DeviceEventSink.Availability(CameraId).Should().BeTrue();
        printer.RequestsNamed("pushing", "pushall").Should().ContainSingle();
        printer.RequestsNamed("info", "get_version").Should().ContainSingle();
    }

    [Fact]
    public async Task A_partial_report_republishes_only_the_device_it_changes()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);
        var announced = host.DeviceEventSink.Discovered.Count;
        var lightStates = host.DeviceEventSink.CanonicalStateChanges.Count(c => c.DeviceSourceId == LightId);

        await printer.ReportAsync(new JsonObject { ["mc_percent"] = 43, ["mc_remaining_time"] = 70 });
        await Wait.Until(
            () => host.DeviceEventSink.Latest<ApplianceDevice>(PrinterId)!.RemainingTime == 70 * 60, "the new remaining time arrives");

        host.DeviceEventSink.Latest<ApplianceDevice>(PrinterId)!
            .UnmappedProperties!.Single(p => p.Key == BambuKeys.Progress).CurrentValue.Should().Be("43");
        host.DeviceEventSink.CanonicalStateChanges.Count(c => c.DeviceSourceId == LightId).Should().Be(lightStates);
        host.DeviceEventSink.Discovered.Count.Should().Be(announced);
    }

    [Fact]
    public async Task A_report_that_repeats_the_state_publishes_nothing()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);
        var published = host.DeviceEventSink.CanonicalStateChanges.Count;

        await printer.ReportAsync(new JsonObject { ["mc_percent"] = 42 });
        await printer.ReportAsync(new JsonObject { ["mc_percent"] = 44 });
        await Wait.Until(
            () => host.DeviceEventSink.Latest<ApplianceDevice>(PrinterId)!
                .UnmappedProperties!.Single(p => p.Key == BambuKeys.Progress).CurrentValue == "44",
            "the changed progress arrives");

        host.DeviceEventSink.CanonicalStateChanges.Count.Should().Be(published + 1);
    }

    [Fact]
    public async Task Pausing_reaches_the_printer_and_the_state_follows()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);

        await plugin.SendDeviceCommandAsync(
            PrinterId,
            DeviceCommand.Single(DeviceType.Appliance, DeviceCommandValue.Enum(BambuKeys.Command, ApplianceCommandTokens.Pause)),
            CancellationToken.None);

        await Wait.Until(
            () => host.DeviceEventSink.Latest<ApplianceDevice>(PrinterId)!.OperationalState == ApplianceOperationalStateTokens.Paused,
            "the printer reports the pause");
        printer.RequestsNamed("print", "pause").Should().ContainSingle();
    }

    [Fact]
    public async Task Switching_the_light_off_reaches_the_printer_and_the_state_follows()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);

        await plugin.SendDeviceCommandAsync(
            LightId, DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(BambuKeys.LightIsOn, false)),
            CancellationToken.None);

        await Wait.Until(() => host.DeviceEventSink.Latest<LightDevice>(LightId)!.IsOn == false, "the light reports off");
    }

    [Fact]
    public async Task Setting_a_fan_speed_and_a_bed_temperature_reaches_the_printer_and_the_state_follows()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);
        const string fanId = "bambu:00M00A000000000:fan:chamber";

        await plugin.SendDeviceCommandAsync(
            fanId, DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Number(BambuKeys.FanPercent, 60)), CancellationToken.None);
        await plugin.SendDeviceCommandAsync(
            PrinterId,
            DeviceCommand.Single(DeviceType.Appliance, DeviceCommandValue.Number("appliance.channels[1].targetTemperature", 70)),
            CancellationToken.None);

        await Wait.Until(() => host.DeviceEventSink.Latest<FanDevice>(fanId)!.Percent == 60, "the fan reports 60 %");
        await Wait.Until(
            () => host.DeviceEventSink.Latest<ApplianceDevice>(PrinterId)!.Channels!.Single(c => c.Index == 1).TargetTemperature == 70,
            "the bed reports its new target");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_command_the_printer_refuses_fails_with_its_reason(bool light)
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);
        printer.CommandRefusal = "mqtt message verify failed";

        var send = () => light ? SwitchLightAsync(plugin) : PauseAsync(plugin);

        (await send.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*refused*mqtt message verify failed*");
    }

    [Fact]
    public async Task A_command_the_printer_does_not_answer_counts_as_sent()
    {
        await using var printer = Fixture.Printer("x1c");
        printer.AnswersCommands = false;
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);
        plugin.AnswerWait = Fast;

        await PauseAsync(plugin);

        printer.RequestsNamed("print", "pause").Should().ContainSingle();
    }

    [Fact]
    public async Task A_command_whose_connection_drops_before_the_answer_is_unconfirmed()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);
        printer.DropsOnCommand = true;

        var send = () => PauseAsync(plugin);

        (await send.Should().ThrowAsync<TimeoutException>()).WithMessage("*may have been carried out*");
    }

    private static Task PauseAsync(BambuLabPlugin plugin) => plugin.SendDeviceCommandAsync(
        PrinterId,
        DeviceCommand.Single(DeviceType.Appliance, DeviceCommandValue.Enum(BambuKeys.Command, ApplianceCommandTokens.Pause)),
        CancellationToken.None);

    private static Task SwitchLightAsync(BambuLabPlugin plugin) => plugin.SendDeviceCommandAsync(
        LightId, DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(BambuKeys.LightIsOn, false)),
        CancellationToken.None);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_printer_that_stops_answering_while_connecting_is_reported_and_tried_again(bool atLogin)
    {
        await using var printer = Fixture.Printer("x1c");
        printer.AnswersLogins = !atLogin;
        printer.AnswersSubscriptions = atLogin;
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(printer, host);
        plugin.ConnectTimeout = TimeSpan.FromMilliseconds(500);

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => printer.UnansweredLogins + printer.UnansweredSubscriptions >= 2, "the plugin tries again");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        plugin.GetHealth().Message.Should().Contain("did not answer");
        plugin.ConnectTimeout = TimeSpan.FromSeconds(15);
        printer.AnswersLogins = true;
        printer.AnswersSubscriptions = true;

        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the plugin connects");
    }

    [Fact]
    public async Task A_replica_that_loses_the_lease_while_connecting_steps_down()
    {
        await using var printer = Fixture.Printer("x1c");
        printer.AnswersLogins = false;
        var shared = new SharedOwnership();
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        await using var plugin = NewPlugin(printer, host);
        plugin.ConnectTimeout = TimeSpan.FromHours(1);
        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => printer.UnansweredLogins == 1, "the plugin waits for the login");

        shared.TakeOver("bambu:00M00A000000000");

        await Wait.Until(() => plugin.GetHealth().Message == BambuLabPlugin.FollowerNote, "the plugin follows");
    }

    [Fact]
    public async Task A_replica_that_loses_the_lease_between_attempts_steps_down()
    {
        await using var printer = Fixture.Printer("x1c");
        printer.AcceptsLogins = false;
        var shared = new SharedOwnership();
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        await using var plugin = NewPlugin(printer, host);
        plugin.ReconnectBackoffMin = TimeSpan.FromHours(1);
        plugin.ReconnectBackoffMax = TimeSpan.FromHours(2);
        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the first attempt failed");

        shared.TakeOver("bambu:00M00A000000000");

        await Wait.Until(() => plugin.GetHealth().Message == BambuLabPlugin.FollowerNote, "the plugin follows");
    }

    [Fact]
    public async Task A_new_instance_that_finds_the_printer_off_marks_its_devices_offline()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        List<string> announced;
        await using (var before = await StartedAsync(printer, host))
        {
            announced = host.DeviceEventSink.Discovered.Select(d => d.SourceId).ToList();
        }

        printer.AcceptsLogins = false;
        await using var after = NewPlugin(printer, host);
        await after.StartAsync(CancellationToken.None);

        await Wait.Until(
            () => announced.All(id => host.DeviceEventSink.Availability(id) == false), "every announced device goes offline");
    }

    [Fact]
    public async Task A_new_instance_marks_a_device_the_printer_no_longer_has_offline()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using (await StartedAsync(printer, host))
        {
        }

        printer.Print["ipcam"]!["rtsp_url"] = "disable";
        await using var after = await StartedAsync(printer, host);

        host.DeviceEventSink.Availability(CameraId).Should().BeFalse();
        host.DeviceEventSink.Availability(LightId).Should().BeTrue();
    }

    [Fact]
    public async Task A_port_nobody_listens_on_is_reported_as_refused()
    {
        int port;
        await using (var gone = Fixture.Printer("x1c"))
        {
            port = gone.Port;
        }

        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(
            printer, host, s => s[BambuLabConfigKeys.Port] = port.ToString(System.Globalization.CultureInfo.InvariantCulture));

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the failure is reported");

        plugin.GetHealth().Message.Should().Contain("refused").And.NotContain("Unspecified");
    }

    [Fact]
    public async Task A_command_before_the_printer_is_connected_is_refused()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(printer, host);

        var send = () => plugin.SendDeviceCommandAsync(
            LightId, DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(BambuKeys.LightIsOn, false)),
            CancellationToken.None);

        (await send.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*not connected*");
    }

    [Fact]
    public async Task A_raw_command_is_refused()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(printer, host);

        var send = () => plugin.SendDeviceCommandAsync(PrinterId, "gcode", "{}", CancellationToken.None);

        await send.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task Without_a_fingerprint_the_plugin_reports_the_printers_and_sends_no_access_code()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(printer, host, s => s.Remove(BambuLabConfigKeys.CertificateSha256));

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.NotConfigured, "the plugin asks for the fingerprint");
        await Wait.Until(() => printer.ConnectionsEnded > 0, "the printer has seen the whole connection");

        plugin.GetHealth().Message.Should().Contain(BambuLabConfig.FormatFingerprint(printer.Fingerprint));
        printer.Handshakes.Should().BePositive();
        printer.Logins.Should().Be(0);
        printer.Requests.Should().BeEmpty();
        host.DeviceEventSink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_printer_with_another_certificate_gets_no_access_code()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(
            printer, host, s => s[BambuLabConfigKeys.CertificateSha256] = new string('0', 64));

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.NotConfigured, "the mismatch is reported");
        await Wait.Until(() => printer.ConnectionsEnded > 0, "the printer has seen the whole connection");

        plugin.GetHealth().Message.Should().Contain(BambuLabConfig.FormatFingerprint(printer.Fingerprint));
        printer.Logins.Should().Be(0);
        printer.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_access_code_is_reported_without_repeating_it()
    {
        await using var printer = Fixture.Printer("x1c");
        printer.AccessCode = "87654321";
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(printer, host);

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.NotConfigured, "the refusal is reported");

        plugin.GetHealth().Message.Should().Contain("access code").And.NotContain(Fixture.AccessCode);
        host.DeviceEventSink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_wrong_serial_number_is_reported_as_degraded()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(printer, host, s => s[BambuLabConfigKeys.Serial] = "00M00A999999999");

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the refusal is reported");

        plugin.GetHealth().Message.Should().Contain("serial number");
    }

    [Fact]
    public async Task A_dropped_connection_marks_every_device_offline_until_the_printer_is_back()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);
        var logins = printer.Logins;

        printer.DropConnections();

        await Wait.Until(
            () => host.DeviceEventSink.Discovered.All(d => host.DeviceEventSink.Availability(d.SourceId) == false),
            "all seven devices go offline");
        await Wait.Until(() => printer.Logins > logins, "the plugin reconnects");
        await Wait.Until(() => host.DeviceEventSink.Availability(PrinterId) == true, "the printer is online again");
        await Wait.Until(() => host.DeviceEventSink.Availability(CameraId) == true, "the camera is online again");
    }

    [Fact]
    public async Task A_printer_that_never_names_its_model_is_published_after_the_wait()
    {
        await using var printer = Fixture.Printer("x1c");
        printer.AnswersVersion = false;
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);

        var state = host.DeviceEventSink.Latest<ApplianceDevice>(PrinterId)!;
        state.UnmappedProperties!.Single(p => p.Key == BambuKeys.Model).CurrentValue.Should().BeNull();
        state.Channels!.Select(c => c.Index).Should().Equal(0, 1);
    }

    [Fact]
    public async Task A_state_reeve_does_not_take_is_published_again_without_dropping_the_printer()
    {
        await using var printer = Fixture.Printer("x1c");
        using var inner = new FakePluginHostServices();
        var host = new ObservableHost(inner) { FailStatePublishing = true };
        await using var plugin = NewPlugin(printer, host);

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => host.FailedPublishes >= 2, "the publish is tried again");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        host.FailStatePublishing = false;

        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the state is published");
        inner.DeviceEventSink.Latest<ApplianceDevice>(PrinterId).Should().NotBeNull();
        printer.Logins.Should().Be(1);
    }

    [Fact]
    public async Task A_printer_that_names_another_serial_number_is_refused()
    {
        await using var printer = Fixture.Printer("x1c");
        printer.ReportSerial("00M00A999999999");
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(printer, host);

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Status is PluginHealthStatus.NotConfigured or PluginHealthStatus.Healthy, "the plugin decides");

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
        plugin.GetHealth().Message.Should().Contain("00M00A999999999").And.Contain("serial number");
        host.DeviceEventSink.Discovered.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("N/A")]
    [InlineData("00m00a000000000")]
    public async Task A_printer_that_names_no_or_the_same_serial_number_is_taken(string? serial)
    {
        await using var printer = Fixture.Printer("x1c");
        printer.ReportSerial(serial);
        using var host = new FakePluginHostServices();

        await using var plugin = await StartedAsync(printer, host);

        host.DeviceEventSink.Discovered.Should().HaveCount(7);
    }

    [Fact]
    public async Task A_laser_engraver_is_refused()
    {
        var modules = JsonNode.Parse("""[{ "name": "ota", "product_name": "Bambu Lab R1", "sw_ver": "01.00.00.00" }]""")!.AsArray();
        await using var printer = new FakeBambuPrinter(Fixture.Serial, Fixture.AccessCode, Fixture.Print("x1c"), modules);
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(printer, host);

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.NotConfigured, "the engraver is refused");

        plugin.GetHealth().Message.Should().Contain("laser engraver");
        host.DeviceEventSink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_partial_report_before_the_full_one_announces_nothing()
    {
        await using var printer = Fixture.Printer("x1c");
        printer.AnswersPushAll = false;
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(printer, host);
        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => printer.RequestsNamed("pushing", "pushall").Count == 1, "the plugin asks for the full state");

        await printer.ReportAsync(new JsonObject { ["gcode_state"] = "RUNNING", ["nozzle_temper"] = 200 });
        await printer.ReportInFullAsync();
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the plugin is Healthy");

        host.DeviceEventSink.Discovered.Should().HaveCount(7);
        host.DeviceEventSink.Discovered.OfType<DiscoveredApplianceDevice>().Single().Channels!.Select(c => c.Index)
            .Should().Equal(0, 1, 2);
    }

    [Fact]
    public async Task A_printer_that_never_sends_its_full_state_is_reported()
    {
        await using var printer = Fixture.Printer("x1c");
        printer.AnswersPushAll = false;
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(printer, host);
        plugin.FullReportLimit = Fast;

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the missing state is reported");

        plugin.GetHealth().Message.Should().Contain("full state").And.Contain("serial number");
        host.DeviceEventSink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_printer_that_falls_silent_goes_offline_and_is_connected_again()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(printer, host);
        plugin.SilenceLimit = Fast;

        await plugin.StartAsync(CancellationToken.None);

        await Wait.Until(() => host.DeviceEventSink.AvailabilityChanges.Any(c => c.DeviceSourceId == PrinterId && !c.Online),
            "the silent printer goes offline");
        await Wait.Until(() => printer.Logins >= 2, "the plugin connects again");
    }

    [Fact]
    public async Task A_printer_that_names_its_model_late_is_asked_again()
    {
        await using var printer = Fixture.Printer("x1c");
        printer.AnswersVersion = false;
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);

        printer.AnswersVersion = true;

        await Wait.Until(
            () => host.DeviceEventSink.Latest<ApplianceDevice>(PrinterId)!
                .UnmappedProperties!.Single(p => p.Key == BambuKeys.Model).CurrentValue == "X1C",
            "the model arrives");
        printer.Logins.Should().Be(1);
    }

    [Fact]
    public async Task A_resync_asked_for_while_the_printer_is_away_happens_when_it_is_back()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);
        printer.AcceptsLogins = false;
        printer.DropConnections();
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the outage is reported");

        await plugin.TriggerResyncAsync(CancellationToken.None);
        printer.AcceptsLogins = true;

        await Wait.Until(() => host.DeviceEventSink.Discovered.Count == 14, "all seven devices are announced a second time");
    }

    [Fact]
    public async Task A_resync_announces_every_device_again()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);

        await plugin.TriggerResyncAsync(CancellationToken.None);

        await Wait.Until(() => host.DeviceEventSink.Discovered.Count == 14, "all seven devices are announced a second time");
        host.DeviceEventSink.CanonicalStateChanges.Count(c => c.DeviceSourceId == LightId).Should().Be(2);
    }

    [Fact]
    public async Task A_printer_that_wants_signed_commands_is_read_only_and_says_how_to_change_that()
    {
        await using var printer = Fixture.Printer("h2d");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);

        plugin.GetHealth().Message.Should().Contain("Developer Mode");
        host.DeviceEventSink.Discovered.OfType<DiscoveredApplianceDevice>().Single().Command.Should().BeNull();
        var send = () => plugin.SendDeviceCommandAsync(
            PrinterId,
            DeviceCommand.Single(DeviceType.Appliance, DeviceCommandValue.Enum(BambuKeys.Command, ApplianceCommandTokens.Resume)),
            CancellationToken.None);
        await send.Should().ThrowAsync<InvalidOperationException>();
        printer.RequestsNamed("print", "resume").Should().BeEmpty();
    }

    [Fact]
    public async Task Turning_developer_mode_on_makes_the_controls_writable()
    {
        await using var printer = Fixture.Printer("h2d");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);

        await printer.ReportAsync(new JsonObject { ["flag3"] = 65536 });

        await Wait.Until(
            () => host.DeviceEventSink.Discovered.OfType<DiscoveredApplianceDevice>().Last().Command is not null,
            "the printer is announced with its commands");
        plugin.GetHealth().Message.Should().BeNull();
    }

    [Fact]
    public async Task The_camera_is_pulled_from_the_configured_address_with_the_access_code()
    {
        await using var printer = Fixture.Printer("x1c");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);

        var ingest = await plugin.GetPlaneIngestAsync(CameraId);

        ingest!.Kind.Should().Be(CameraPlaneIngestKind.Pull);
        ingest.Address.Should().Be(new Uri("rtsps://127.0.0.1:322/streaming/live/1"));
        ingest.Username.Should().Be("bblp");
        ingest.Password.Should().Be(Fixture.AccessCode);
        (await plugin.GetPlaneIngestAsync(PrinterId)).Should().BeNull();
    }

    [Fact]
    public async Task A_printer_with_its_live_view_off_offers_no_camera_ingest()
    {
        await using var printer = Fixture.Printer("h2d");
        using var host = new FakePluginHostServices();
        await using var plugin = await StartedAsync(printer, host);

        (await plugin.GetPlaneIngestAsync(CameraId)).Should().BeNull();
    }

    [Fact]
    public async Task Only_one_replica_connects_and_the_follower_stays_healthy()
    {
        await using var printer = Fixture.Printer("x1c");
        var shared = new SharedOwnership();
        using var hostA = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        using var hostB = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        await using var a = NewPlugin(printer, hostA);
        await using var b = NewPlugin(printer, hostB);

        await a.StartAsync(CancellationToken.None);
        await Wait.Until(() => hostA.DeviceEventSink.CanonicalStateChanges.Count > 0, "the first replica publishes");
        await b.StartAsync(CancellationToken.None);
        var attempts = shared.AcquireAttempts;
        await Wait.Until(() => shared.AcquireAttempts >= attempts + 3, "the follower retries the lease");

        printer.Logins.Should().Be(1);
        hostB.DeviceEventSink.Discovered.Should().BeEmpty();
        b.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        b.GetHealth().Message.Should().Be(BambuLabPlugin.FollowerNote);
        (await b.GetPlaneIngestAsync(CameraId))!.Address.Should().Be(new Uri("rtsps://127.0.0.1:322/streaming/live/1"));
    }

    [Fact]
    public async Task A_follower_forwards_a_command_to_the_replica_that_holds_the_printer()
    {
        await using var printer = Fixture.Printer("x1c");
        var shared = new SharedOwnership();
        shared.TakeOver("bambu:00M00A000000000");
        var forwarding = new ForwardingOwnership(shared.ForReplica());
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(forwarding);
        await using var plugin = NewPlugin(printer, host);
        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Message == BambuLabPlugin.FollowerNote, "the plugin follows");
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(BambuKeys.LightIsOn, false));

        await plugin.SendDeviceCommandAsync(LightId, command, CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);

        forwarding.Commands.Should().Equal(("bambu:00M00A000000000", LightId, command));
        forwarding.Resyncs.Should().Equal("bambu:00M00A000000000");
        printer.Logins.Should().Be(0);
    }

    [Fact]
    public async Task Losing_the_lease_closes_the_connection_without_marking_the_devices_offline()
    {
        await using var printer = Fixture.Printer("x1c");
        var shared = new SharedOwnership();
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        await using var plugin = NewPlugin(printer, host);
        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => printer.Subscribers == 1, "the plugin is connected");
        await Wait.Until(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "the plugin publishes");

        shared.TakeOver("bambu:00M00A000000000");

        await Wait.Until(() => printer.Subscribers == 0, "the plugin closes the connection");
        await Wait.Until(() => plugin.GetHealth().Message == BambuLabPlugin.FollowerNote, "the plugin follows");
        host.DeviceEventSink.AvailabilityChanges.Where(c => c.DeviceSourceId is PrinterId or LightId or CameraId)
            .Should().NotBeEmpty().And.OnlyContain(c => c.Online);
    }

    [Fact]
    public async Task A_replica_that_lost_the_lease_with_its_connection_marks_nothing_offline()
    {
        await using var printer = Fixture.Printer("x1c");
        var shared = new SharedOwnership();
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        await using var plugin = NewPlugin(printer, host);
        plugin.LeaseProbeInterval = TimeSpan.FromHours(1);
        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth() is { Status: PluginHealthStatus.Healthy, Message: null }, "the plugin publishes");

        shared.TakeOver("bambu:00M00A000000000");
        printer.DropConnections();

        await Wait.Until(() => plugin.GetHealth().Message == BambuLabPlugin.FollowerNote, "the plugin follows");
        host.DeviceEventSink.AvailabilityChanges.Where(c => c.DeviceSourceId is PrinterId or LightId or CameraId)
            .Should().NotBeEmpty().And.OnlyContain(c => c.Online);
    }

    [Fact]
    public async Task Stopping_closes_the_connection_and_releases_the_lease()
    {
        await using var printer = Fixture.Printer("x1c");
        var shared = new SharedOwnership();
        using var host = new FakePluginHostServices().With<IPluginConnectionOwnership>(shared.ForReplica());
        var plugin = NewPlugin(printer, host);
        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => printer.Subscribers == 1, "the plugin is connected");

        await plugin.StopAsync(CancellationToken.None);

        await Wait.Until(() => printer.Subscribers == 0, "the connection is closed");
        shared.ReleaseCount.Should().Be(1);
    }

    [Fact]
    public async Task A_wrong_configuration_is_reported_and_nothing_starts()
    {
        using var host = new FakePluginHostServices();
        await using var plugin = new BambuLabPlugin(
            Guid.NewGuid(), new Dictionary<string, string> { [BambuLabConfigKeys.Host] = "192.0.2.10" }, host);

        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
        plugin.GetHealth().Message.Should().Contain("serial number");
    }

    private sealed class ForwardingOwnership(IPluginConnectionOwnership inner) : IPluginConnectionOwnership
    {
        public List<(string ResourceId, string SourceId, DeviceCommand Command)> Commands { get; } = [];

        public List<string> Resyncs { get; } = [];

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default) =>
            inner.TryAcquireAsync(resourceId, cancellationToken);

        public Task SendDeviceCommandToHolderAsync(
            string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            Commands.Add((resourceId, deviceSourceId, command));
            return Task.CompletedTask;
        }

        public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken)
        {
            Resyncs.Add(resourceId);
            return Task.CompletedTask;
        }
    }
}
