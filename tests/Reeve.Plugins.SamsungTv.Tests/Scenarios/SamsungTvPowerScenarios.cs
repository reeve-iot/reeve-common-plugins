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
        await plugin.StartAsync(CancellationToken.None);
        await plugin.RefreshAsync(CancellationToken.None);
    }

    private async Task<IReadOnlyList<string>> KeysAfterMarkerAsync(SamsungTvPlugin plugin, int expected)
    {
        await plugin.SendDeviceCommandAsync(DeviceId, "sendKey", """{"key":"KEY_HOME"}""", CancellationToken.None);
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
    public async Task Another_TV_at_the_address_gets_neither_the_token_nor_a_key()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        await tv.SetAsync(Settings(("device_id", "uuid:another"), ("wifi_mac", "aa:bb:cc:dd:ee:02")));
        var before = await tv.ConnectionsAsync();
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);

        await StartAsync(plugin);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        plugin.GetHealth().Message.Should().Contain("Another TV");
        var off = () => SendAsync(plugin, Power(false));
        await off.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Another TV*");
        var key = () => SendAsync(plugin, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));
        await key.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Another TV*");
        (await tv.ConnectionsAsync()).Should().Be(before);
    }
}
