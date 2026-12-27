using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.UniFiProtect.Protocol;

namespace Reeve.Plugins.UniFiProtect.Tests;

public sealed class ConsoleFaultTests
{
    [Fact]
    public async Task A_refused_api_key_is_named_in_the_health_report_without_the_key()
    {
        await using var running = await RunningPlugin.StartAsync(
            configuration => configuration[ProtectConfiguration.ApiKeyKey] = "wrong-key-value", awaitDevices: false);

        await Awaiting.Eventually(
            () => running.Plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the refusal to be reported");

        running.Plugin.GetHealth().Message.Should().Contain("refused the API key").And.NotContain("wrong-key-value");
        running.Host.DeviceEventSink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task The_api_key_reaches_no_log_line_when_the_console_refuses_it_or_breaks_the_streams()
    {
        var log = new RecordingLogger();
        await using var direct = await DirectPlugin.StartAsync(logger: log);
        await direct.ConnectedAsync();
        await direct.Simulator.DropSubscribersAsync();
        await direct.FailedAsync();
        direct.Simulator.RefuseEveryKey = true;
        await direct.Clock.AdvancePastPauseAsync(UniFiProtectPlugin.ReconnectDelay);

        await Awaiting.Eventually(() => log.Lines.Any(line => line.Contains("refused the API key")), "the refusal to be logged");

        log.Lines.Should().NotContain(line => line.Contains(direct.Simulator.ApiKey));
    }

    [Fact]
    public async Task A_certificate_that_does_not_match_the_pin_is_not_trusted()
    {
        await using var running = await RunningPlugin.StartAsync(
            configuration => configuration[ProtectConfiguration.PinnedCertKey] = new string('A', 64), awaitDevices: false);

        await Awaiting.Eventually(
            () => running.Plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the distrust to be reported");

        running.Simulator.SubscriberCount("devices").Should().Be(0);
        running.Host.DeviceEventSink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_outbound_http_the_plugin_says_which_permission_it_lacks()
    {
        await using var running = await RunningPlugin.StartAsync(grantEgress: false, awaitDevices: false);

        running.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.Degraded && health.Message!.Contains("http.outbound"));
        var command = () => running.Input.SendDeviceCommandAsync($"light-{World.Floodlight}",
            DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true)), CancellationToken.None);
        (await command.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*http.outbound*nothing was sent*");
    }

    [Fact]
    public async Task A_configuration_that_cannot_be_used_is_reported_and_nothing_is_dialled()
    {
        await using var running = await RunningPlugin.StartAsync(
            configuration => configuration[ProtectConfiguration.ControllerUrlKey] = "http://192.0.2.1", awaitDevices: false);

        running.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.NotConfigured && health.Message!.Contains("https"));
    }

    [Fact]
    public async Task When_the_console_drops_the_streams_the_devices_go_unavailable_and_come_back_on_the_same_lease()
    {
        var ownership = new SwitchableOwnership(grants: true);
        await using var direct = await DirectPlugin.StartAsync(ownership);
        await direct.ConnectedAsync();
        await direct.Simulator.StartEventAsync("motion", World.Driveway);
        await direct.Host.EventuallyState<CameraDevice>($"camera-{World.Driveway}", camera => camera.Motion == true, "motion");

        await direct.Simulator.DropSubscribersAsync();
        await direct.Host.EventuallyUnavailable($"light-{World.Floodlight}");
        direct.Host.Latest<CameraDevice>($"camera-{World.Driveway}")!.Motion.Should().BeFalse(
            "nothing reports the end of a motion whose stream is gone");
        await direct.Simulator.UpdateDeviceAsync("lights", World.Floodlight, new JsonObject { ["isLightOn"] = true });
        await direct.Clock.AdvancePastPauseAsync(UniFiProtectPlugin.ReconnectDelay);

        var back = await direct.Host.EventuallyState<LightDevice>(
            $"light-{World.Floodlight}", light => light.IsOn, "the reconnection to read the console again");
        back.Brightness.Should().Be(50);
        await direct.ConnectedAsync();
        ownership.Acquisitions.Should().Be(1);
    }

    [Fact]
    public async Task A_replica_without_the_lease_stays_healthy_opens_no_stream_and_still_writes_commands()
    {
        var ownership = new SwitchableOwnership(grants: false);
        await using var direct = await DirectPlugin.StartAsync(ownership);
        await direct.StandingByAsync();

        await direct.Plugin.SendDeviceCommandAsync($"light-{World.Floodlight}", TurnOn, CancellationToken.None);
        await direct.Plugin.TriggerResyncAsync(CancellationToken.None);

        direct.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        direct.Simulator.SubscriberCount("devices").Should().Be(0);
        direct.Host.DeviceEventSink.Discovered.Should().BeEmpty();
        direct.Simulator.Requests.Should().ContainSingle(request => request.Path == $"/lights/{World.Floodlight}");
        ownership.ResyncsSentToHolder.Should().Be(1);

        ownership.Grant();
        await direct.Clock.AdvancePastPauseAsync(UniFiProtectPlugin.LeaseRetryInterval);
        await direct.Host.EventuallyState<LightDevice>(
            $"light-{World.Floodlight}", light => light.IsOn, "the replica to take the console over once it gets the lease");
    }

    [Fact]
    public async Task A_lease_that_cannot_be_asked_for_is_a_not_now_and_is_asked_for_again()
    {
        var ownership = new SwitchableOwnership(grants: true) { Fails = true };
        await using var direct = await DirectPlugin.StartAsync(ownership);
        await direct.StandingByAsync();
        direct.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        direct.Simulator.SubscriberCount("devices").Should().Be(0);

        ownership.Fails = false;
        await direct.Clock.AdvancePastPauseAsync(UniFiProtectPlugin.LeaseRetryInterval);

        await direct.ConnectedAsync();
    }

    [Fact]
    public async Task Losing_the_lease_closes_the_streams_without_marking_the_devices_offline()
    {
        var ownership = new SwitchableOwnership(grants: true);
        await using var direct = await DirectPlugin.StartAsync(ownership);
        await direct.ConnectedAsync();

        ownership.Revoke();

        await Awaiting.Eventually(
            () => direct.Simulator.SubscriberCount("devices") == 0 && !ownership.Held, "the streams to close");
        await direct.StandingByAsync();
        direct.Host.DeviceEventSink.AvailabilityChanges.Should().NotContain(change =>
            change.DeviceSourceId == $"light-{World.Floodlight}" && !change.Online);
        direct.Host.Latest<LightDevice>($"light-{World.Floodlight}")!.Online.Should().BeTrue();
    }

    [Fact]
    public async Task A_lease_lost_without_a_signal_is_noticed_by_the_probe()
    {
        var ownership = new SwitchableOwnership(grants: true) { Signals = false };
        await using var direct = await DirectPlugin.StartAsync(ownership);
        await direct.ConnectedAsync();

        ownership.Revoke();
        direct.Clock.Advance(UniFiProtectPlugin.LeaseProbeInterval);

        await direct.StandingByAsync();
        direct.Simulator.SubscriberCount("devices").Should().Be(0);
    }

    [Fact]
    public async Task A_replica_that_gets_the_lease_back_but_no_console_reports_no_old_reading()
    {
        var ownership = new SwitchableOwnership(grants: true);
        await using var direct = await DirectPlugin.StartAsync(ownership);
        await direct.ConnectedAsync();
        ownership.Revoke();
        await direct.StandingByAsync();
        direct.Host.DeviceEventSink.Reset();
        direct.Simulator.RefuseEveryKey = true;

        ownership.Grant();
        await direct.Clock.AdvancePastPauseAsync(UniFiProtectPlugin.LeaseRetryInterval);

        await direct.Host.EventuallyUnavailable($"light-{World.Floodlight}");
        direct.Host.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_console_that_redirects_a_stream_is_not_followed_with_the_api_key()
    {
        await using var direct = await DirectPlugin.StartAsync(prepare: simulator => simulator.RedirectStreams = true);

        await direct.FailedAsync();

        direct.Simulator.RedirectsFollowed.Should().Be(0);
        direct.Plugin.GetHealth().Message.Should().Contain("did not open its");
    }

    [Fact]
    public async Task A_console_that_never_answers_the_stream_request_is_given_up_after_the_time_limit()
    {
        await using var direct = await DirectPlugin.StartAsync(prepare: simulator => simulator.HoldStreams = true);
        await direct.Simulator.HeldStreams.First.WaitAsync(Awaiting.Limit);

        direct.Clock.Advance(ProtectSocket.OpenTimeout);

        await direct.FailedAsync();
        direct.Plugin.GetHealth().Message.Should().Contain("in time");
    }

    [Fact]
    public async Task A_resync_the_connection_does_not_survive_fails_and_says_so()
    {
        await using var direct = await DirectPlugin.StartConnectedAsync();
        direct.Simulator.HoldLists = true;

        var resync = direct.Plugin.TriggerResyncAsync(CancellationToken.None);
        await direct.Simulator.HeldLists.First.WaitAsync(Awaiting.Limit);
        await direct.Simulator.DropSubscribersAsync();

        var outcome = () => resync.WaitAsync(Awaiting.Limit);
        (await outcome.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*ended during the resync*");
    }

    [Fact]
    public async Task A_command_the_console_does_not_answer_in_time_is_reported_as_possibly_carried_out()
    {
        using var host = new FakePluginHostServices().With<IHttpEgress>(new SilentEgress());
        await using var plugin = new UniFiProtectPlugin(
            Guid.NewGuid(), World.Configuration("https://192.0.2.1"), host, new ManualClock());
        await plugin.StartAsync(CancellationToken.None);

        var command = () => plugin.SendDeviceCommandAsync($"light-{World.Floodlight}", TurnOn, CancellationToken.None);

        (await command.Should().ThrowAsync<TimeoutException>()).WithMessage("*in time*may have carried it out*");
    }

    [Theory]
    [InlineData("https://[2001:db8::1]:8443", "2001:db8::1")]
    [InlineData("https://192.0.2.1", "192.0.2.1")]
    [InlineData("https://Console.Example", "console.example")]
    public async Task The_pin_is_registered_for_the_name_the_tls_handshake_uses(string url, string host)
    {
        var egress = new SilentEgress();
        using var services = new FakePluginHostServices().With<IHttpEgress>(egress);
        await using var plugin = new UniFiProtectPlugin(Guid.NewGuid(), World.Configuration(url), services, new ManualClock());

        await plugin.StartAsync(CancellationToken.None);

        egress.Requested!.TrustedCertificates!.Keys.Should().Equal(host);
    }

    private static DeviceCommand TurnOn
        => DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true));
}
