using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Reolink.Simulator;
using Xunit;

namespace Reeve.Plugins.Reolink.Tests;

public class ResilienceTests
{
    [Fact]
    public async Task A_device_that_stops_answering_goes_offline_and_comes_back()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);

        rig.Simulator.Unresponsive = true;

        await rig.UntilAsync(
            () => rig.Host.Recorded.AvailabilityChanges.Last(a => a.DeviceSourceId == Rig.Camera()) is { Online: false }
               && rig.Host.Recorded.AvailabilityChanges.Last(a => a.DeviceSourceId == Rig.Siren()) is { Online: false },
            "camera and siren offline");
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        rig.Plugin.GetHealth().Message.Should().Contain("HTTP 503");

        rig.Simulator.Unresponsive = false;

        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.UntilOnlineAsync(Rig.Siren());
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_command_while_the_device_is_away_fails()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());
        rig.Simulator.Unresponsive = true;
        await rig.UntilAsync(
            () => rig.Host.Recorded.AvailabilityChanges.Last(a => a.DeviceSourceId == Rig.Camera()) is { Online: false }, "offline");

        var send = () => rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));

        await send.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_device_that_forgot_the_session_is_logged_into_again()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());

        rig.Simulator.ExpireSessions();

        await rig.UntilAsync(
            () => rig.Host.Recorded.AvailabilityChanges.Count(a => a.DeviceSourceId == Rig.Camera() && a.Online) >= 2,
            "online again after the session was lost");
        rig.Simulator.LoginCount.Should().Be(2);
    }

    [Fact]
    public async Task A_wrong_password_is_reported_without_repeating_it()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), configure: c => c[ReolinkConfig.PasswordKey] = "not-the-password");

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded);

        rig.Plugin.GetHealth().Message.Should().Contain("check the user name and the password").And.NotContain("not-the-password");
        rig.Host.Recorded.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_outbound_http_the_plugin_says_which_grant_is_missing()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost(grantHttp: false));

        var health = rig.Plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("http.outbound");
        rig.Simulator.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task An_invalid_configuration_is_reported_and_nothing_is_contacted()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), configure: c => c[ReolinkConfig.PortKey] = "http");

        var health = rig.Plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain(ReolinkConfig.PortKey);
        rig.Simulator.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_is_refused_the_lease_stays_a_healthy_follower_and_leaves_the_device_alone()
    {
        var ownership = new FakeOwnership { Grant = false };
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));

        await rig.UntilFollowingAsync();

        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        rig.Simulator.Received.Should().BeEmpty();
        rig.Host.Recorded.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_follower_takes_the_device_once_the_lease_is_free()
    {
        var ownership = new FakeOwnership { Grant = false };
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));
        await rig.UntilFollowingAsync();

        ownership.Grant = true;

        await rig.UntilOnlineAsync(Rig.Camera());
    }

    [Fact]
    public async Task A_replica_that_loses_the_lease_stops_polling_and_does_not_mark_the_camera_offline()
    {
        var ownership = new FakeOwnership();
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));
        await rig.UntilOnlineAsync(Rig.Camera());

        ownership.Revoke();

        await rig.UntilFollowingAsync();
        await rig.UntilAsync(() => ownership.Released == 1, "the lease released");
        rig.Host.Recorded.AvailabilityChanges.Should().NotContain(a => !a.Online);
        var polls = rig.Simulator.Received.Count;
        var attempts = ownership.Attempts;
        await rig.UntilAsync(() => ownership.Attempts >= attempts + 3, "three more attempts to take the lease");
        rig.Simulator.Received.Count.Should().Be(polls);
    }

    [Fact]
    public async Task A_resync_on_a_follower_goes_to_the_holder()
    {
        var ownership = new FakeOwnership { Grant = false };
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));
        await rig.UntilFollowingAsync();

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        ownership.Resyncs.Should().ContainSingle().Which.Should().Be($"reolink:{Rig.InstanceId}");
    }

    [Fact]
    public async Task A_resync_reads_the_device_again()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera());
        rig.Simulator.Change(d => d.Channels[0].FloodlightBrightness = 12);

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).LightBrightness == 12, "the new brightness");
    }

    [Fact]
    public async Task Stopping_logs_out_and_releases_the_lease()
    {
        var ownership = new FakeOwnership();
        var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));
        await using var simulator = rig.Simulator;
        await rig.UntilOnlineAsync(Rig.Camera());

        await rig.Plugin.StopAsync(CancellationToken.None);

        simulator.LogoutCount.Should().Be(1);
        ownership.Released.Should().Be(1);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unknown);
    }
}
