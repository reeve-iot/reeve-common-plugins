using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.UniFiProtect.Simulator;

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
    public async Task When_the_console_drops_the_streams_the_devices_go_offline_and_come_back_on_reconnect()
    {
        await using var simulator = await ProtectSimulator.StartAsync();
        using var host = new FakePluginHostServices().With<IHttpEgress>(new PinningEgress());
        await using var plugin = new UniFiProtectPlugin(Guid.NewGuid(), World.Configuration(simulator), host)
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(20),
        };
        await plugin.StartAsync(CancellationToken.None);
        await host.EventuallyState<LightDevice>($"light-{World.Floodlight}", light => light.Online, "the first connection");

        await simulator.DropSubscribersAsync();
        await host.EventuallyState<LightDevice>($"light-{World.Floodlight}", light => !light.Online, "the outage");
        await simulator.UpdateDeviceAsync("lights", World.Floodlight, new JsonObject { ["isLightOn"] = true });

        var back = await host.EventuallyState<LightDevice>(
            $"light-{World.Floodlight}", light => light.Online && light.IsOn, "the reconnection to read the console again");
        back.Brightness.Should().Be(50);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_replica_without_the_lease_stays_healthy_opens_no_stream_and_still_writes_commands()
    {
        await using var simulator = await ProtectSimulator.StartAsync();
        var ownership = new SwitchableOwnership(grants: false);
        using var host = new FakePluginHostServices()
            .With<IHttpEgress>(new PinningEgress())
            .With<IPluginConnectionOwnership>(ownership);
        await using var plugin = new UniFiProtectPlugin(Guid.NewGuid(), World.Configuration(simulator), host)
        {
            LeaseRetryInterval = TimeSpan.FromMilliseconds(20),
        };
        await plugin.StartAsync(CancellationToken.None);
        await Awaiting.Eventually(
            () => plugin.GetHealth().Message?.Contains("Another replica") is true, "the replica to stand by");

        await plugin.SendDeviceCommandAsync($"light-{World.Floodlight}",
            DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true)), CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        simulator.SubscriberCount("devices").Should().Be(0);
        host.DeviceEventSink.Discovered.Should().BeEmpty();
        simulator.Requests.Should().ContainSingle(request => request.Path == $"/lights/{World.Floodlight}");
        ownership.ResyncsSentToHolder.Should().Be(1);

        ownership.Grant();
        await host.EventuallyState<LightDevice>(
            $"light-{World.Floodlight}", light => light.IsOn, "the replica to take the console over once it gets the lease");
    }

    [Fact]
    public async Task Losing_the_lease_closes_the_streams_without_marking_the_devices_offline()
    {
        await using var simulator = await ProtectSimulator.StartAsync();
        var ownership = new SwitchableOwnership(grants: true);
        using var host = new FakePluginHostServices()
            .With<IHttpEgress>(new PinningEgress())
            .With<IPluginConnectionOwnership>(ownership);
        await using var plugin = new UniFiProtectPlugin(Guid.NewGuid(), World.Configuration(simulator), host)
        {
            LeaseRetryInterval = TimeSpan.FromMilliseconds(20),
        };
        await plugin.StartAsync(CancellationToken.None);
        await host.EventuallyState<LightDevice>($"light-{World.Floodlight}", light => light.Online, "the first connection");

        ownership.Revoke();

        await Awaiting.Eventually(() => simulator.SubscriberCount("devices") == 0 && !ownership.Held, "the streams to close");
        await Awaiting.Eventually(
            () => plugin.GetHealth().Message?.Contains("Another replica") is true, "the replica to stand by");
        host.DeviceEventSink.AvailabilityChanges.Should().NotContain(change =>
            change.DeviceSourceId == $"light-{World.Floodlight}" && !change.Online);
        host.Latest<LightDevice>($"light-{World.Floodlight}")!.Online.Should().BeTrue();
    }
}
