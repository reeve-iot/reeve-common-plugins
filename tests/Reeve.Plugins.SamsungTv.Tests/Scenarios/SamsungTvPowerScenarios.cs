using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;
using static Reeve.Plugins.SamsungTv.Scenarios.SamsungTvTestHost;

namespace Reeve.Plugins.SamsungTv.Scenarios;

public abstract class SamsungTvPowerScenarios(ISimulatedTv tv)
{
    private const string DeviceId = "uuid:6a1c2f0e-5b1d-4c3a-9d2e-0123456789ab";

    private static Task SendAsync(SamsungTvPlugin plugin, params DeviceCommandValue[] values) =>
        plugin.SendDeviceCommandAsync(DeviceId, Command(values), CancellationToken.None);

    private static DeviceCommandValue Power(bool on) => DeviceCommandValue.Toggle("mediaplayer.isOn", on);

    private static async Task StartAsync(SamsungTvPlugin plugin)
    {
        await plugin.StartAndPollAsync();
        await plugin.RefreshAsync(CancellationToken.None);
    }

    private async Task<IReadOnlyList<string>> KeysAfterMarkerAsync(SamsungTvPlugin plugin, int expected)
    {
        await plugin.SendDeviceCommandAsync(DeviceId, "sendKey", """{"sendKey":{"key":"KEY_HOME"}}""", CancellationToken.None);
        return await tv.KeysAsync(expected);
    }

    [Fact]
    public async Task Switching_off_a_TV_in_standby_succeeds_and_presses_nothing()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        await tv.SetAsync(Settings(("power", "standby"), ("remote_in_standby", true)));
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);

        await SendAsync(plugin, Power(false));

        LastState(host).IsOn.Should().BeFalse();
        await tv.SetAsync(Settings(("power", "on")));
        (await KeysAfterMarkerAsync(plugin, 1)).Should().Equal("Click:KEY_HOME");
    }

    [Fact]
    public async Task Switching_off_a_TV_that_does_not_answer_succeeds()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("reports_power_state", false)));
        var config = await PairAsync(tv);
        await tv.SetAsync(Settings(("power", "standby")));
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);

        await SendAsync(plugin, Power(false));

        LastState(host).IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task A_key_for_a_TV_in_standby_is_refused_without_opening_its_remote_control()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        await tv.SetAsync(Settings(("power", "standby"), ("remote_in_standby", true)));
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);
        var before = await tv.ConnectionsAsync();

        var key = () => SendAsync(plugin, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));

        await key.Should().ThrowAsync<InvalidOperationException>().WithMessage("*was not sent*");
        (await tv.ConnectionsAsync()).Should().Be(before);
    }

    [Theory]
    [InlineData("on", false)]
    [InlineData("standby", true)]
    public async Task A_power_change_together_with_another_value_is_refused_before_anything_is_sent(string power, bool switchOn)
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv, wakeAddress: tv.Host);
        await tv.SetAsync(Settings(("power", power)));
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);

        var both = () => SendAsync(plugin, Power(switchOn), DeviceCommandValue.OpenEnum("mediaplayer.source", "HDMI"));

        await both.Should().ThrowAsync<InvalidOperationException>().WithMessage("*nothing was sent*");
        await tv.SetAsync(Settings(("power", "on")));
        (await KeysAfterMarkerAsync(plugin, 1)).Should().Equal("Click:KEY_HOME");
        (await tv.StateAsync())["wakePackets"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Switching_on_soon_after_switching_off_lets_the_TV_be_switched_off_again()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv, wakeAddress: tv.Host);
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);

        await SendAsync(plugin, Power(false));
        await SendAsync(plugin, Power(true));
        await tv.StateWhenAsync("wakePackets", 1);
        await tv.SetAsync(Settings(("power", "on")));
        await SendAsync(plugin, Power(false));

        (await tv.KeysAsync(2)).Should().Equal("Click:KEY_POWER", "Click:KEY_POWER");
    }

    [Fact]
    public async Task A_TV_without_a_hardware_address_that_is_on_takes_the_switch_on_and_refuses_it_when_off()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("wifi_mac", "")));
        var config = await PairAsync(tv);
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);

        await SendAsync(plugin, Power(true));
        await SendAsync(plugin, Power(false));

        var on = () => SendAsync(plugin, Power(true));
        await on.Should().ThrowAsync<InvalidOperationException>().WithMessage("*hardware address*");
    }

    [Fact]
    public async Task A_start_while_the_TV_is_off_reports_the_state_and_leaves_the_known_capabilities_alone()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        await tv.SetAsync(Settings(("power", "standby")));
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);

        await StartAsync(plugin);

        LastState(host).IsOn.Should().BeFalse();
        host.DeviceEventSink.Discovered.Should().BeEmpty();
        host.DeviceEventSink.CapabilityChanges.Should().BeEmpty();

        await tv.SetAsync(Settings(("power", "on")));
        await plugin.RefreshAsync(CancellationToken.None);
        host.DeviceEventSink.CapabilityChanges.Should().ContainSingle()
            .Which.Descriptor.Capabilities.Select(c => c.Key).Should().Contain("mediaplayer.volume");
    }

    [Fact]
    public async Task A_stale_token_with_nobody_at_the_screen_is_a_problem_and_the_TV_is_not_asked_at_every_poll()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        config["token"] = "forgotten";
        await tv.SetAsync(Settings(("pairing", "ignore"), ("pairing_timeout", 0.05)));
        var clock = new SteppedClock();
        using var host = Host();
        await using var plugin = Plugin(tv, config, host, clock: clock);
        await StartAsync(plugin);

        LastState(host).IsOn.Should().BeTrue();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        plugin.GetHealth().Message.Should().Contain("does not let Reeve use its remote control");
        host.InMemoryIssueRegistry.AssertIssueRaised(SamsungTvPlugin.NotLetInIssue);

        var asked = await tv.ConnectionsAsync();
        await plugin.RefreshAsync(CancellationToken.None);
        await plugin.RefreshAsync(CancellationToken.None);
        (await tv.ConnectionsAsync()).Should().Be(asked);

        await tv.SetAsync(Settings(("pairing", "accept")));
        clock.Advance(TimeSpan.FromMinutes(5));
        await plugin.RefreshAsync(CancellationToken.None);

        (await tv.ConnectionsAsync()).Should().Be(asked + 1);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        host.InMemoryIssueRegistry.OpenIssues.Should().BeEmpty();
    }

    [Fact]
    public async Task Off_with_a_failing_device_information_still_presses_power_over_the_open_connection()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);
        await tv.SetAsync(Settings(("device_info_status", 500)));
        await plugin.RefreshAsync(CancellationToken.None);
        LastState(host).IsOn.Should().BeTrue();

        await SendAsync(plugin, Power(false));

        (await tv.KeysAsync(1)).Should().Equal("Click:KEY_POWER");
    }

    [Fact]
    public async Task Off_is_refused_and_no_state_is_reported_while_it_is_not_known_what_answers()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        await tv.SetAsync(Settings(("device_info_status", 500)));
        var before = await tv.ConnectionsAsync();
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);

        var off = () => SendAsync(plugin, Power(false));

        await off.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not tell its device information*");
        host.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        (await tv.ConnectionsAsync()).Should().Be(before);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Off_for_a_TV_that_does_not_let_Reeve_in_fails_and_asks_on_the_screen_once(bool reportsPowerState)
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("reports_power_state", reportsPowerState)));
        var config = await PairAsync(tv);
        config["token"] = "forgotten";
        await tv.SetAsync(Settings(("pairing", "ignore"), ("pairing_timeout", 0.05)));
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);
        await plugin.RefreshAsync(CancellationToken.None);
        var asked = await tv.ConnectionsAsync();

        var off = () => SendAsync(plugin, Power(false));

        await off.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not let Reeve use its remote control*");
        (await tv.ConnectionsAsync()).Should().Be(asked + 1);
    }

    [Fact]
    public async Task A_Frame_TV_that_goes_off_before_the_last_press_is_switched_off_and_not_connected_again()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("frame", true), ("power_off_at_press", 20), ("reports_power_state", false), ("remote_in_standby", true)));
        var config = await PairAsync(tv);
        using var host = Host();
        await using var plugin = Plugin(tv, config, host, betweenKeys: TimeSpan.FromMilliseconds(20));
        await StartAsync(plugin);
        var opened = await tv.ConnectionsAsync();

        await SendAsync(plugin, Power(false));

        LastState(host).IsOn.Should().BeFalse();
        var state = await tv.StateAsync();
        state["settings"]!["power"]!.GetValue<string>().Should().Be("standby");
        state["connections"]!.GetValue<int>().Should().Be(opened);
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(20, true)]
    [InlineData(3, false)]
    public async Task A_Frame_TV_that_drops_the_connection_and_stays_on_fails_the_switch_off_every_time(int press, bool reportsPowerState)
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("frame", true), ("drop_at_press", press), ("reports_power_state", reportsPowerState)));
        var config = await PairAsync(tv);
        using var host = Host();
        await using var plugin = Plugin(tv, config, host, betweenKeys: TimeSpan.FromMilliseconds(20));
        await StartAsync(plugin);
        var opened = await tv.ConnectionsAsync();

        var off = () => SendAsync(plugin, Power(false));

        await off.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not tell that it is off*");
        (await tv.ConnectionsAsync()).Should().Be(opened);
        LastState(host).IsOn.Should().BeTrue();
        await tv.SetAsync(Settings(("drop_at_press", 0)));
        await SendAsync(plugin, Power(false));
        (await tv.StateWhenAsync("idle", 0))["settings"]!["power"]!.GetValue<string>().Should().Be("standby");
        LastState(host).IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task Off_fails_for_a_TV_that_answers_without_a_power_state_while_its_remote_control_does_not_open()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("reports_power_state", false)));
        var config = await PairAsync(tv);
        await tv.SetAsync(Settings(("tls_remote", false)));
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);

        var off = () => SendAsync(plugin, Power(false));

        await off.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not known whether it is on*");
        plugin.GetHealth().Message.Should().Contain("does not open on port");
    }

    [Fact]
    public async Task A_TV_without_a_power_state_that_does_not_let_Reeve_in_is_not_asked_at_every_poll()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("reports_power_state", false)));
        var config = await PairAsync(tv);
        config["token"] = "forgotten";
        await tv.SetAsync(Settings(("pairing", "ignore"), ("pairing_timeout", 0.05)));
        var clock = new SteppedClock();
        using var host = Host();
        await using var plugin = Plugin(tv, config, host, clock: clock);
        await StartAsync(plugin);
        var asked = await tv.ConnectionsAsync();

        await plugin.RefreshAsync(CancellationToken.None);
        await plugin.RefreshAsync(CancellationToken.None);
        (await tv.ConnectionsAsync()).Should().Be(asked);

        await tv.SetAsync(Settings(("pairing", "accept")));
        clock.Advance(TimeSpan.FromMinutes(5));
        await plugin.RefreshAsync(CancellationToken.None);
        LastState(host).IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task A_TV_without_a_power_state_that_Reeve_wakes_is_asked_at_every_poll_until_it_had_time_to_start()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("reports_power_state", false)));
        var config = await PairAsync(tv, wakeAddress: tv.Host);
        config["token"] = "forgotten";
        await tv.SetAsync(Settings(("pairing", "ignore"), ("pairing_timeout", 0.05)));
        var clock = new SteppedClock();
        using var host = Host();
        await using var plugin = Plugin(tv, config, host, clock: clock);
        await StartAsync(plugin);

        await SendAsync(plugin, Power(true));
        LastState(host).IsOn.Should().BeFalse();
        clock.Advance(TimeSpan.FromMinutes(2));
        var asked = await tv.ConnectionsAsync();
        await plugin.RefreshAsync(CancellationToken.None);
        (await tv.ConnectionsAsync()).Should().Be(asked);

        await SendAsync(plugin, Power(true));
        await tv.SetAsync(Settings(("pairing", "accept")));
        clock.Advance(TimeSpan.FromSeconds(10));
        await plugin.RefreshAsync(CancellationToken.None);
        LastState(host).IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task Volume_and_mute_for_a_TV_in_standby_are_refused_even_when_its_volume_service_answers()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);
        await tv.SetAsync(Settings(("power", "standby"), ("upnp_in_standby", true)));

        var volume = () => SendAsync(plugin, DeviceCommandValue.Number("mediaplayer.volume", 77));

        await volume.Should().ThrowAsync<InvalidOperationException>().WithMessage("*is off*");
        (await tv.StateAsync())["settings"]!["volume"]!.GetValue<int>().Should().Be(10);
    }

    [Fact]
    public async Task A_remote_control_that_does_not_answer_degrades_the_instance_while_volume_still_works()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        await tv.SetAsync(Settings(("tls_remote", false)));
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await StartAsync(plugin);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        plugin.GetHealth().Message.Should().Contain("remote control does not answer");
        await SendAsync(plugin, DeviceCommandValue.Number("mediaplayer.volume", 25));
        LastState(host).Volume.Should().Be(25);
    }

    [Theory]
    [InlineData("upnp")]
    [InlineData("apps_supported")]
    public async Task A_start_before_the_TV_tells_everything_declares_nothing_until_it_does(string late)
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        await tv.SetAsync(Settings((late, false)));
        using var host = Host();
        await using var plugin = Plugin(tv, config, host, appListWait: TimeSpan.FromMilliseconds(50));
        await StartAsync(plugin);

        LastState(host).IsOn.Should().BeTrue();
        host.DeviceEventSink.CapabilityChanges.Should().BeEmpty();

        await tv.SetAsync(Settings((late, true)));
        var asked = plugin.WhenAppsArriveAsync();
        await plugin.RefreshAsync(CancellationToken.None);
        await asked;
        await plugin.RefreshAsync(CancellationToken.None);

        var declared = host.DeviceEventSink.CapabilityChanges.Should().ContainSingle().Subject.Descriptor.Capabilities;
        declared.Select(c => c.Key).Should().Contain("mediaplayer.volume");
        ((DiscoveredMediaPlayerDevice)host.DeviceEventSink.Discovered.Single()).Source!.AllowedValues.Should().Contain("Netflix");
    }

    [Fact]
    public async Task A_refusal_after_nobody_answered_leaves_only_the_refusal_open()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        config["token"] = "forgotten";
        await tv.SetAsync(Settings(("pairing", "ignore"), ("pairing_timeout", 0.05)));
        var clock = new SteppedClock();
        using var host = Host();
        await using var plugin = Plugin(tv, config, host, clock: clock);
        await StartAsync(plugin);
        host.InMemoryIssueRegistry.AssertIssueRaised(SamsungTvPlugin.NotLetInIssue);

        await tv.SetAsync(Settings(("pairing", "deny")));
        clock.Advance(TimeSpan.FromMinutes(5));
        await plugin.RefreshAsync(CancellationToken.None);

        host.InMemoryIssueRegistry.AssertIssueRaised(SamsungTvPlugin.PairingRefusedIssue);
        host.InMemoryIssueRegistry.AssertIssueCleared(SamsungTvPlugin.NotLetInIssue);
        host.InMemoryIssueRegistry.OpenIssues.Should().ContainSingle();
    }
}
