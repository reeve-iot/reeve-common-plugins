using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.Broadlink.Simulator;

namespace Reeve.Plugins.Broadlink.Tests;

public sealed class FailureTests
{
    [Fact]
    public async Task A_device_that_forgets_the_session_is_authenticated_again_without_going_offline()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();

        rig.Simulated.ExpireSession();
        await rig.NextStateAsync();
        await rig.NextStateAsync();

        rig.Simulated.AuthenticationCount.Should().Be(2);
        rig.Events.AvailabilityChanges.Should().NotContain(change => !change.Online);
    }

    [Fact]
    public async Task A_locked_device_reports_how_to_unlock_it_and_connects_once_unlocked()
    {
        await using var rig = await Rig.StartAsync("sp2", simulated => simulated.Locked = true);

        await Wait.Until(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the lock is reported");
        rig.Plugin.GetHealth().Message.Should().Be(BroadlinkPlugin.LockedMessage);
        rig.Events.Discovered.Should().BeEmpty();

        rig.Simulated.Locked = false;
        await rig.ConnectedAsync();
        await Wait.Until(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the plugin recovers");
    }

    [Theory]
    [InlineData("lb1", "LB1")]
    [InlineData("unknown", "0x9999")]
    public async Task A_device_the_plugin_does_not_support_is_named_and_never_announced(string kind, string named)
    {
        await using var rig = await Rig.StartAsync(kind);

        await Wait.Until(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.NotConfigured, "the device is refused");

        rig.Plugin.GetHealth().Message.Should().Contain(named);
        rig.Events.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_that_stops_answering_goes_offline_and_comes_back()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();

        rig.Simulated.Silent = true;
        await Wait.Until(() => rig.Events.AvailabilityChanges.LastOrDefault() is { Online: false }, "the device is marked offline");
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);

        rig.Simulated.Silent = false;
        await Wait.Until(() => rig.Events.AvailabilityChanges.Last().Online, "the device is back online");
        await Wait.Until(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the plugin is healthy again");
    }

    [Fact]
    public async Task A_command_while_the_device_is_unreachable_fails_and_says_nothing_was_sent()
    {
        await using var rig = await Rig.StartAsync("sp2", simulated => simulated.Silent = true);
        await Wait.Until(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the device is unreachable");

        var act = () => rig.SwitchAsync(1, true);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*not connected*");
    }

    [Fact]
    public async Task A_plugin_with_a_wrong_configuration_reports_it_and_starts_nothing()
    {
        using var host = new FakePluginHostServices();
        await using var plugin = new BroadlinkPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["Host"] = "010.0.0.1" }, host);

        await plugin.StartAsync(CancellationToken.None);

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("leading zero");
    }

    [Fact]
    public async Task The_watchdog_of_the_device_is_fed_at_connect_and_then_on_its_interval()
    {
        await using var simulated = Rig.Simulate("sp2");
        using var host = Rig.NewHost();
        await using var plugin = Rig.NewPlugin(simulated, host);
        plugin.HeartbeatInterval = TimeSpan.FromMilliseconds(50);

        await plugin.StartAsync(CancellationToken.None);

        await Wait.Until(() => simulated.WatchdogFeeds >= 3, "the watchdog is fed repeatedly");
    }

    [Fact]
    public async Task The_watchdog_is_not_fed_on_every_poll()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();

        await rig.NextStateAsync();
        await rig.NextStateAsync();
        await rig.NextStateAsync();

        rig.Simulated.WatchdogFeeds.Should().Be(1);
    }

    [Fact]
    public async Task Stopping_the_plugin_ends_its_polling()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();

        await rig.Plugin.StopAsync(CancellationToken.None);
        var published = rig.Events.CanonicalStateChanges.Count;
        rig.Behaviour<PlugBehaviour>().On = false;
        await using var probe = await (await Rig.StartAsync("sp2")).ConnectedAsync();
        await probe.NextStateAsync();

        rig.Events.CanonicalStateChanges.Count.Should().Be(published);
    }
}
