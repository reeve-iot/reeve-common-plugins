using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Xunit;
using static Reeve.Plugins.SamsungTv.Scenarios.SamsungTvTestHost;

namespace Reeve.Plugins.SamsungTv.Scenarios;

public abstract class SamsungTvPluginScenarios(ISimulatedTv tv)
{
    private const string DeviceId = "uuid:6a1c2f0e-5b1d-4c3a-9d2e-0123456789ab";

    private async Task<(SamsungTvPlugin Plugin, FakePluginHostServices Host)> StartPairedAsync(
        Action<Dictionary<string, string>>? change = null, ISettingsStoreAccess? settings = null)
    {
        var config = await PairAsync(tv, wakeAddress: tv.Host);
        change?.Invoke(config);
        var host = Host(settings: settings);
        var plugin = Plugin(tv, config, host);
        await plugin.StartAsync(CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);
        return (plugin, host);
    }

    private static Task SendAsync(SamsungTvPlugin plugin, params DeviceCommandValue[] values) =>
        plugin.SendDeviceCommandAsync(DeviceId, Command(values), CancellationToken.None);

    [Fact]
    public async Task A_TV_that_is_on_is_reported_with_its_power_volume_and_sources()
    {
        await tv.StartTestAsync();
        var (plugin, host) = await StartPairedAsync();
        await using var _ = plugin;
        using var __ = host;

        var discovered = host.DeviceEventSink.Discovered.Last().Should().BeOfType<DiscoveredMediaPlayerDevice>().Subject;
        discovered.SourceId.Should().Be(DeviceId);
        discovered.FriendlyName.Should().Be("[TV] Living room");
        discovered.Source!.AllowedValues.Should().Equal("TV", "HDMI", "Internet", "Netflix", "YouTube");
        discovered.Volume.Should().NotBeNull();
        discovered.IsOn!.IsControllable.Should().BeTrue();

        var keys = host.DeviceEventSink.CapabilityChanges.Last().Descriptor.Capabilities.Select(c => c.Key);
        keys.Should().BeEquivalentTo(
            "mediaplayer.isOn", "mediaplayer.state", "mediaplayer.source", "mediaplayer.command", "mediaplayer.volume", "mediaplayer.isMuted");

        var state = LastState(host);
        state.Online.Should().BeTrue();
        state.IsOn.Should().BeTrue();
        state.State.Should().Be(MediaPlayerStateTokens.On);
        state.Volume.Should().Be(10);
        state.IsMuted.Should().BeFalse();
        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeTrue();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);

        var client = (await tv.StateAsync())["clients"]!.AsArray().Should().ContainSingle().Subject!;
        client["name"]!.GetValue<string>().Should().Be("Reeve");
        client["tls"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Volume_and_mute_are_set_on_the_TV_and_read_back()
    {
        await tv.StartTestAsync();
        var (plugin, host) = await StartPairedAsync();
        await using var _ = plugin;
        using var __ = host;

        await SendAsync(plugin, DeviceCommandValue.Number("mediaplayer.volume", 37), DeviceCommandValue.Toggle("mediaplayer.isMuted", true));

        var settings = (await tv.StateAsync())["settings"]!;
        settings["volume"]!.GetValue<int>().Should().Be(37);
        settings["muted"]!.GetValue<bool>().Should().BeTrue();
        LastState(host).Volume.Should().Be(37);
        LastState(host).IsMuted.Should().BeTrue();
    }

    [Fact]
    public async Task A_volume_changed_with_the_remote_control_shows_at_the_next_refresh()
    {
        await tv.StartTestAsync();
        var (plugin, host) = await StartPairedAsync();
        await using var _ = plugin;
        using var __ = host;

        await tv.SetAsync(Settings(("volume", 55), ("muted", true)));
        await plugin.TriggerResyncAsync(CancellationToken.None);

        LastState(host).Volume.Should().Be(55);
        LastState(host).IsMuted.Should().BeTrue();
    }

    [Fact]
    public async Task Playback_commands_press_the_keys_of_the_remote_control()
    {
        await tv.StartTestAsync();
        var (plugin, host) = await StartPairedAsync();
        await using var _ = plugin;
        using var __ = host;

        foreach (var token in MediaPlayerCommandTokens.All)
            await SendAsync(plugin, DeviceCommandValue.Enum("mediaplayer.command", token));

        (await tv.KeysAsync(5)).Should().Equal(
            "Click:KEY_PLAY", "Click:KEY_PAUSE", "Click:KEY_STOP", "Click:KEY_CHUP", "Click:KEY_CHDOWN");
    }

    [Fact]
    public async Task A_source_starts_the_app_or_presses_the_input_key()
    {
        await tv.StartTestAsync();
        var (plugin, host) = await StartPairedAsync();
        await using var _ = plugin;
        using var __ = host;

        await SendAsync(plugin, DeviceCommandValue.OpenEnum("mediaplayer.source", "Netflix"));
        await SendAsync(plugin, DeviceCommandValue.OpenEnum("mediaplayer.source", "Internet"));
        await SendAsync(plugin, DeviceCommandValue.OpenEnum("mediaplayer.source", "HDMI"));

        var state = await tv.StateWhenAsync(s => s["launched"]!.AsArray().Count >= 2 && s["keys"]!.AsArray().Count >= 1);
        var launched = state["launched"]!.AsArray();
        launched.Select(l => $"{l!["action_type"]}:{l["appId"]}").Should().Equal(
            "DEEP_LINK:3201907018807", "NATIVE_LAUNCH:org.tizen.browser");
        (await tv.KeysAsync(1)).Should().Equal("Click:KEY_HDMI");

        var unknown = () => SendAsync(plugin, DeviceCommandValue.OpenEnum("mediaplayer.source", "Teletext"));
        await unknown.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no source or app named 'Teletext'*");
    }

    [Fact]
    public async Task A_command_with_a_value_the_TV_cannot_take_sends_none_of_its_values()
    {
        await tv.StartTestAsync();
        var (plugin, host) = await StartPairedAsync();
        await using var _ = plugin;
        using var __ = host;

        var act = () => SendAsync(plugin,
            DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play),
            DeviceCommandValue.OpenEnum("mediaplayer.source", "Teletext"));

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await tv.KeysAsync(0)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_raw_sendKey_command_presses_the_keys_in_order()
    {
        await tv.StartTestAsync();
        var (plugin, host) = await StartPairedAsync();
        await using var _ = plugin;
        using var __ = host;

        await plugin.SendDeviceCommandAsync(DeviceId, "sendKey", """{"keys":["KEY_1","KEY_2","KEY_ENTER"]}""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "sendKey", """{"key":"KEY_HOME"}""", CancellationToken.None);

        (await tv.KeysAsync(4)).Should().Equal("Click:KEY_1", "Click:KEY_2", "Click:KEY_ENTER", "Click:KEY_HOME");
    }

    [Fact]
    public async Task Switching_off_presses_power_and_reports_the_TV_as_off_but_online()
    {
        await tv.StartTestAsync();
        var (plugin, host) = await StartPairedAsync();
        await using var _ = plugin;
        using var __ = host;

        await SendAsync(plugin, DeviceCommandValue.Toggle("mediaplayer.isOn", false));

        (await tv.KeysAsync(1)).Should().Equal("Click:KEY_POWER");
        (await tv.StateAsync())["settings"]!["power"]!.GetValue<string>().Should().Be("standby");
        var state = LastState(host);
        state.IsOn.Should().BeFalse();
        state.State.Should().Be(MediaPlayerStateTokens.Off);
        state.Online.Should().BeTrue();
        state.Volume.Should().BeNull();

        var key = () => SendAsync(plugin, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));
        await key.Should().ThrowAsync<InvalidOperationException>().WithMessage("*switching off*");
    }

    [Fact]
    public async Task Switching_on_sends_a_wake_packet_with_the_hardware_address_of_the_TV()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("power", "standby")));
        var (plugin, host) = await StartPairedAfterStandbyAsync();
        await using var _ = plugin;
        using var __ = host;
        LastState(host).IsOn.Should().BeFalse();

        await SendAsync(plugin, DeviceCommandValue.Toggle("mediaplayer.isOn", true));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var packets = (await tv.StateAsync())["wakePackets"]!.AsArray();
        while (packets.Count == 0)
        {
            await Task.Delay(20, deadline.Token);
            packets = (await tv.StateAsync())["wakePackets"]!.AsArray();
        }
        packets[0]!.GetValue<string>().Should().Be("aa:bb:cc:dd:ee:01");
    }

    private async Task<(SamsungTvPlugin Plugin, FakePluginHostServices Host)> StartPairedAfterStandbyAsync()
    {
        await tv.SetAsync(Settings(("power", "on")));
        var config = await PairAsync(tv, wakeAddress: tv.Host);
        await tv.SetAsync(Settings(("power", "standby")));
        var host = Host();
        var plugin = Plugin(tv, config, host);
        await plugin.StartAsync(CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);
        return (plugin, host);
    }

    [Fact]
    public async Task A_TV_in_standby_is_off_and_comes_back_when_it_is_switched_on()
    {
        await tv.StartTestAsync();
        var (plugin, host) = await StartPairedAfterStandbyAsync();
        await using var _ = plugin;
        using var __ = host;

        LastState(host).State.Should().Be(MediaPlayerStateTokens.Off);
        LastState(host).Online.Should().BeTrue();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        var key = () => SendAsync(plugin, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));
        await key.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not answer*");

        await tv.SetAsync(Settings(("power", "on")));
        await plugin.TriggerResyncAsync(CancellationToken.None);

        LastState(host).State.Should().Be(MediaPlayerStateTokens.On);
        LastState(host).Volume.Should().Be(10);
    }

    [Fact]
    public async Task A_TV_that_tells_no_power_state_is_on_while_its_remote_control_opens()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("reports_power_state", false)));
        var (plugin, host) = await StartPairedAsync();
        await using var _ = plugin;
        using var __ = host;
        LastState(host).IsOn.Should().BeTrue();

        await tv.SetAsync(Settings(("power", "standby")));
        (await ResyncUntilAsync(plugin, host, s => s.IsOn == false)).IsOn.Should().BeFalse();

        await tv.SetAsync(Settings(("power", "on")));
        (await ResyncUntilAsync(plugin, host, s => s.IsOn == true)).IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task A_Frame_TV_is_switched_off_by_holding_power()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("frame", true)));
        var (plugin, host) = await StartPairedAsync();
        await using var _ = plugin;
        using var __ = host;

        await SendAsync(plugin, DeviceCommandValue.Toggle("mediaplayer.isOn", false));

        var keys = await tv.KeysAsync(41);
        keys.Should().HaveCount(41);
        keys.Take(40).Should().AllBe("Press:KEY_POWER");
        keys[40].Should().Be("Release:KEY_POWER");
        var state = await tv.StateWhenAsync(s => s["settings"]!["power"]!.GetValue<string>() == "standby");
        state["settings"]!["power"]!.GetValue<string>().Should().Be("standby");
        state["artMode"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task A_TV_that_refuses_the_token_goes_offline_with_a_problem_that_says_what_to_do()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("pairing", "deny")));
        var config = await PairAsyncWithAcceptThenDenyAsync();
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);

        await plugin.StartAsync(CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);

        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeFalse();
        host.InMemoryIssueRegistry.AssertIssueRaised(SamsungTvPlugin.PairingRefusedIssue).Message.Should().Contain("pair it again");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        var key = () => plugin.SendDeviceCommandAsync(
            DeviceId, Command(DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play)), CancellationToken.None);
        await key.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not accept Reeve*");
    }

    [Fact]
    public async Task A_device_that_shows_another_certificate_than_the_paired_TV_gets_no_token()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        config["certificate"] = new string('A', 64);
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);

        await plugin.StartAsync(CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);

        (await tv.StateAsync())["settings"]!["tokens"]!.AsArray().Should().ContainSingle();
        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeFalse();
        host.InMemoryIssueRegistry.AssertIssueRaised(SamsungTvPlugin.PairingRefusedIssue).Message.Should().Contain("another certificate");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task A_refusal_met_by_a_command_is_reported_at_the_next_refresh()
    {
        await tv.StartTestAsync();
        var config = await PairAsyncWithAcceptThenDenyAsync();
        await tv.SetAsync(Settings(("power", "standby")));
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await plugin.StartAsync(CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);
        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeTrue();
        await tv.SetAsync(Settings(("power", "on")));

        var key = () => plugin.SendDeviceCommandAsync(DeviceId, "sendKey", """{"key":"KEY_HOME"}""", CancellationToken.None);
        await key.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not accept Reeve*");
        await plugin.TriggerResyncAsync(CancellationToken.None);

        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeFalse();
        host.InMemoryIssueRegistry.AssertIssueRaised(SamsungTvPlugin.PairingRefusedIssue);
    }

    private async Task<Dictionary<string, string>> PairAsyncWithAcceptThenDenyAsync()
    {
        await tv.SetAsync(Settings(("pairing", "accept")));
        var config = await PairAsync(tv);
        await tv.SetAsync(Settings(("pairing", "deny")));
        config["token"] = "forgotten";
        return config;
    }

    [Fact]
    public async Task A_new_token_that_the_TV_gives_after_asking_again_is_saved_as_a_secret()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        config["token"] = "forgotten";
        var store = new RecordingSettingsStore(config);
        using var host = Host(settings: store);
        await using var plugin = Plugin(tv, config, host);

        await plugin.StartAsync(CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);

        var tokens = (await tv.StateAsync())["settings"]!["tokens"]!.AsArray();
        store.Saved.Should().NotBeNull();
        store.Saved!["token"].Should().Be(tokens[^1]!.GetValue<string>()).And.NotBe("forgotten");
        store.Saved["host"].Should().Be(tv.Host);
        store.Sensitive.Should().Equal("token");
        LastState(host).IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task Without_the_volume_service_volume_and_mute_are_not_offered_and_are_refused()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("upnp", false)));
        var (plugin, host) = await StartPairedAsync();
        await using var _ = plugin;
        using var __ = host;

        var discovered = (DiscoveredMediaPlayerDevice)host.DeviceEventSink.Discovered.Last();
        discovered.Volume.Should().BeNull();
        discovered.IsMuted.Should().BeNull();
        LastState(host).Volume.Should().BeNull();
        host.DeviceEventSink.CapabilityChanges.Last().Descriptor.Capabilities.Select(c => c.Key)
            .Should().NotContain("mediaplayer.volume").And.NotContain("mediaplayer.isMuted");

        var act = () => SendAsync(plugin, DeviceCommandValue.Number("mediaplayer.volume", 20));
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*volume service*");
    }

    [Fact]
    public async Task A_TV_that_answers_no_app_list_offers_the_input_keys_only()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("apps_supported", false)));
        var config = await PairAsync(tv);
        using var host = Host();
        await using var plugin = Plugin(tv, config, host, appListWait: TimeSpan.FromMilliseconds(50));

        await plugin.StartAsync(CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);

        ((DiscoveredMediaPlayerDevice)host.DeviceEventSink.Discovered.Last()).Source!.AllowedValues.Should().Equal("TV", "HDMI");
    }

    [Fact]
    public async Task A_replica_without_the_TV_forwards_commands_to_the_one_that_holds_it()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        var shared = new SharedOwnership();
        var holderReplica = shared.ForReplica();
        var followerReplica = shared.ForReplica();
        using var holderHost = Host(holderReplica);
        using var followerHost = Host(followerReplica);
        await using var holder = Plugin(tv, config, holderHost);
        await using var follower = Plugin(tv, config, followerHost);
        holderReplica.Plugin = holder;
        followerReplica.Plugin = follower;

        await holder.StartAsync(CancellationToken.None);
        await holder.TriggerResyncAsync(CancellationToken.None);
        await follower.StartAsync(CancellationToken.None);
        await follower.TriggerResyncAsync(CancellationToken.None);

        followerHost.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
        follower.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        (await tv.StateAsync())["clients"]!.AsArray().Should().ContainSingle();

        await follower.SendDeviceCommandAsync(
            DeviceId, Command(DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Pause)), CancellationToken.None);
        await follower.SendDeviceCommandAsync(DeviceId, "sendKey", """{"key":"KEY_MENU"}""", CancellationToken.None);

        (await tv.KeysAsync(2)).Should().Equal("Click:KEY_PAUSE", "Click:KEY_MENU");
        shared.HolderCalls.Should().Be(2);

        await holder.StopAsync(CancellationToken.None);
        shared.IsHeld(DeviceId).Should().BeFalse();
        await follower.TriggerResyncAsync(CancellationToken.None);
        LastState(followerHost).IsOn.Should().BeTrue();
    }
}
