using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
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
        await using var rig = await (await Rig.StartAsync(
            "sp2", configure: plugin => plugin.RequestTimeout = TimeSpan.FromMilliseconds(200))).ConnectedAsync();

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
        await using var rig = await Rig.StartAsync(
            "sp2", simulated => simulated.Silent = true, plugin => plugin.RequestTimeout = TimeSpan.FromMilliseconds(200));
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

    [Fact]
    public async Task A_device_that_answers_the_watchdog_packet_is_not_taken_for_a_faulty_one()
    {
        await using var rig = await (await Rig.StartAsync(
            "sp2", simulated => simulated.AnswersWatchdog = true, plugin => plugin.HeartbeatInterval = TimeSpan.Zero)).ConnectedAsync();

        await Wait.Until(() => rig.Simulated.WatchdogFeeds >= 4, "the watchdog is fed on several polls");
        await rig.NextStateAsync();

        rig.Simulated.AuthenticationCount.Should().Be(1);
        rig.Events.AvailabilityChanges.Should().NotContain(change => !change.Online);
    }

    [Fact]
    public async Task The_watchdog_is_fed_before_a_poll_interval_would_outlast_it()
    {
        await using var rig = await Rig.StartAsync("sp2", configure: plugin =>
        {
            plugin.Time = new SkippingTime(TimeSpan.FromSeconds(60));
            plugin.PollIntervalOverride = TimeSpan.FromSeconds(90);
        });

        await Wait.Until(() => rig.Events.CanonicalStateChanges.Count >= 4, "the plug is polled several times");
        await rig.Plugin.StopAsync(CancellationToken.None);

        rig.Simulated.WatchdogFeeds.Should().BeGreaterThanOrEqualTo(rig.Events.CanonicalStateChanges.Count);
    }

    [Fact]
    public async Task A_command_the_device_does_not_confirm_ends_in_a_timeout_that_says_it_may_have_run()
    {
        await using var rig = await (await Rig.StartAsync("sp2", configure: plugin =>
        {
            plugin.PollIntervalOverride = TimeSpan.FromHours(1);
            plugin.RequestTimeout = TimeSpan.FromMilliseconds(200);
        })).ConnectedAsync();
        rig.Simulated.Silent = true;

        var act = () => rig.SwitchAsync(1, false);

        (await act.Should().ThrowAsync<TimeoutException>()).WithMessage("*may have been executed*");
    }

    [Fact]
    public async Task Stopping_the_plugin_ends_a_command_that_waits_for_the_device()
    {
        await using var rig = await (await Rig.StartAsync("sp2", configure: plugin =>
        {
            plugin.PollIntervalOverride = TimeSpan.FromHours(1);
            plugin.RequestTimeout = TimeSpan.FromHours(1);
        })).ConnectedAsync();
        rig.Simulated.Silent = true;

        var pending = rig.SwitchAsync(1, false);
        await rig.Plugin.StopAsync(CancellationToken.None);

        (await ((Func<Task>)(() => pending)).Should().ThrowAsync<TimeoutException>()).WithMessage("*may have been executed*");
    }

    [Fact]
    public async Task A_changed_descriptor_the_host_did_not_take_is_announced_again()
    {
        await using var simulated = Rig.Simulate("sp4b");
        var plug = (JsonPlugBehaviour)simulated.Behaviour;
        plug.State["power"] = -1;
        var sink = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        host.Logger.Returns(NullLogger.Instance);
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.TryGet<IObjectStorageAccess>().Returns((IObjectStorageAccess?)null);
        var states = 0;
        sink.When(s => s.DeviceStateChangedAsync(
                Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()))
            .Do(_ => Interlocked.Increment(ref states));
        await using var plugin = Rig.NewPlugin(simulated, host);
        plugin.PollIntervalOverride = TimeSpan.FromHours(1);
        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => Volatile.Read(ref states) > 0, "the plug is connected");
        Task SwitchAsync(bool on) => plugin.SendDeviceCommandAsync(
            "broadlink-34ea34000006",
            DeviceCommand.Single(DeviceType.Outlet, DeviceCommandValue.Toggle("outlet.channels[1].isOn", on)),
            CancellationToken.None);

        plug.State["power"] = 5000;
        var taken = new List<TypedDiscoveredDevice>();
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            taken.Add(call.Arg<TypedDiscoveredDevice>());
            return taken.Count == 1 ? Task.FromException(new InvalidOperationException("the host is busy")) : Task.CompletedTask;
        });
        await SwitchAsync(true);
        await SwitchAsync(false);

        taken.Should().HaveCount(2);
        taken[1].Should().BeOfType<DiscoveredOutletDevice>().Which.PowerWatts.Should().NotBeNull();
    }
}
