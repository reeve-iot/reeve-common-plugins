using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;
using static Reeve.Plugins.SamsungTv.Scenarios.SamsungTvTestHost;

namespace Reeve.Plugins.SamsungTv.Scenarios;

public abstract class SamsungTvIdentityScenarios(ISimulatedTv tv)
{
    private const string DeviceId = "uuid:6a1c2f0e-5b1d-4c3a-9d2e-0123456789ab";

    public static TheoryData<string> Impostors => new("another", "nameless", "zeros", "silent");

    private static JsonObject Become(string who) => who switch
    {
        "another" => Settings(("device_id", "uuid:another"), ("wifi_mac", "aa:bb:cc:dd:ee:02")),
        "nameless" => Settings(("device_id", ""), ("wifi_mac", "aa:bb:cc:dd:ee:02")),
        "zeros" => Settings(("device_id", ""), ("wifi_mac", "00:00:00:00:00:00")),
        _ => Settings(("device_info_status", 404)),
    };

    private static DeviceCommandValue[] EveryCommand =>
    [
        DeviceCommandValue.Toggle("mediaplayer.isOn", false),
        DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play),
        DeviceCommandValue.Number("mediaplayer.volume", 77),
        DeviceCommandValue.Toggle("mediaplayer.isMuted", true),
        DeviceCommandValue.OpenEnum("mediaplayer.source", "HDMI"),
        DeviceCommandValue.OpenEnum("mediaplayer.source", "Netflix"),
    ];

    private async Task NothingReachesItAsync(SamsungTvPlugin plugin, int connections)
    {
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        foreach (var value in EveryCommand)
        {
            var command = () => plugin.SendDeviceCommandAsync(DeviceId, Command(value), CancellationToken.None);
            await command.Should().ThrowAsync<InvalidOperationException>();
        }
        var key = () => plugin.SendDeviceCommandAsync(DeviceId, "sendKey", """{"key":"KEY_HOME"}""", CancellationToken.None);
        await key.Should().ThrowAsync<InvalidOperationException>();

        var state = await tv.StateAsync();
        state["connections"]!.GetValue<int>().Should().Be(connections);
        state["keys"]!.AsArray().Should().BeEmpty();
        state["launched"]!.AsArray().Should().BeEmpty();
        state["settings"]!["volume"]!.GetValue<int>().Should().Be(10);
        state["settings"]!["muted"]!.GetValue<bool>().Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Impostors))]
    public async Task A_device_that_is_not_known_to_be_the_paired_TV_gets_nothing_from_the_start(string who)
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        await tv.SetAsync(Become(who));
        var before = await tv.ConnectionsAsync();
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);

        await plugin.StartAsync(CancellationToken.None);
        await plugin.RefreshAsync(CancellationToken.None);

        host.DeviceEventSink.CanonicalStateChanges.Should().NotContain(c => ((MediaPlayerDevice)c.State).IsOn == true);
        await NothingReachesItAsync(plugin, before);
    }

    [Theory]
    [InlineData("another", true)]
    [InlineData("nameless", true)]
    [InlineData("zeros", true)]
    [InlineData("silent", true)]
    [InlineData("another", false)]
    [InlineData("nameless", false)]
    [InlineData("zeros", false)]
    [InlineData("silent", false)]
    public async Task A_device_that_takes_the_address_of_a_running_TV_gets_nothing(string who, bool reportsPowerState)
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("reports_power_state", reportsPowerState)));
        var config = await PairAsync(tv);
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await plugin.StartAsync(CancellationToken.None);
        await plugin.RefreshAsync(CancellationToken.None);
        LastState(host).IsOn.Should().BeTrue();

        await tv.SetAsync(Settings(("power", "standby")));
        await plugin.WhenChannelClosedAsync();
        await plugin.RefreshAsync(CancellationToken.None);
        await tv.SetAsync(Become(who));
        await tv.SetAsync(Settings(("power", "on")));
        var before = await tv.ConnectionsAsync();
        await plugin.RefreshAsync(CancellationToken.None);

        LastState(host).IsOn.Should().BeFalse();
        await NothingReachesItAsync(plugin, before);
    }

    [Fact]
    public async Task Volume_is_refused_as_soon_as_another_TV_answers_even_before_the_next_refresh()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await plugin.StartAsync(CancellationToken.None);
        await plugin.RefreshAsync(CancellationToken.None);
        await tv.SetAsync(Become("another"));

        var volume = () => plugin.SendDeviceCommandAsync(
            DeviceId, Command(DeviceCommandValue.Number("mediaplayer.volume", 77)), CancellationToken.None);

        await volume.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Another TV*");
        (await tv.StateAsync())["settings"]!["volume"]!.GetValue<int>().Should().Be(10);
    }

    [Fact]
    public async Task Volume_is_refused_while_the_address_does_not_tell_who_answers_and_a_key_uses_the_open_connection()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await plugin.StartAsync(CancellationToken.None);
        await plugin.RefreshAsync(CancellationToken.None);
        await tv.SetAsync(Become("silent"));

        var volume = () => plugin.SendDeviceCommandAsync(
            DeviceId, Command(DeviceCommandValue.Number("mediaplayer.volume", 77)), CancellationToken.None);
        await volume.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Nothing was sent*");
        await plugin.SendDeviceCommandAsync(DeviceId, "sendKey", """{"key":"KEY_HOME"}""", CancellationToken.None);

        (await tv.StateAsync())["settings"]!["volume"]!.GetValue<int>().Should().Be(10);
        (await tv.KeysAsync(1)).Should().Equal("Click:KEY_HOME");
    }

    [Fact]
    public async Task A_TV_that_tells_only_its_hardware_address_is_still_the_paired_one()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        await tv.SetAsync(Settings(("device_id", "")));
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);

        await plugin.StartAsync(CancellationToken.None);
        await plugin.RefreshAsync(CancellationToken.None);

        LastState(host).IsOn.Should().BeTrue();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }
}
