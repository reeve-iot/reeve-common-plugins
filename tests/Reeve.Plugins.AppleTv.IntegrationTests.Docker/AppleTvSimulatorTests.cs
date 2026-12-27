using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.AppleTv.Support;
using Xunit;

namespace Reeve.Plugins.AppleTv.IntegrationTests;

[Collection(AppleTvSimulatorCollection.Name)]
public sealed class AppleTvSimulatorTests(AppleTvSimulatorFixture tv)
{
    private const string DeviceId = "5D797FD3-3538-427E-A47B-A32FC6CF3A6A";
    private const string PlayerId = "com.github.postlund.pyatv";

    private PairingRun Pairing(ObservedHost host, bool nowPlaying = true, string companionPort = "49153") => new(
        new AppleTvPluginFactory(), host, new() { ["host"] = tv.Host, ["nowPlaying"] = nowPlaying, ["companionPort"] = companionPort });

    private async Task<Dictionary<string, string>> PairAsync(ObservedHost host, bool nowPlaying = true)
    {
        var run = Pairing(host, nowPlaying);
        await run.StartAsync();
        var result = await run.EnterAsync(AppleTvPluginFactory.CompanionPinStepId, AppleTvSimulatorFixture.Pin);
        if (nowPlaying) result = await run.EnterAsync(AppleTvPluginFactory.AirPlayPinStepId, AppleTvSimulatorFixture.Pin);
        return PairingRun.ConfigOf(result);
    }

    private static AppleTvPlugin Plugin(Dictionary<string, string> config, ObservedHost host) => new(Guid.NewGuid(), config, host)
    {
        ReconnectDelay = TimeSpan.FromMilliseconds(50),
        FirstReconnectDelay = TimeSpan.FromMilliseconds(50),
        LongestReconnectDelay = TimeSpan.FromMilliseconds(200),
    };

    private async Task<AppleTvPlugin> StartedAsync(ObservedHost host, bool nowPlaying = true)
    {
        await tv.StartTestAsync();
        var plugin = Plugin(await PairAsync(host, nowPlaying), host);
        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(s => s.Online, "a first state");
        await tv.DoAsync("forget");
        return plugin;
    }

    [Fact]
    public async Task Both_PINs_pair_the_two_protocols_and_the_name_comes_from_mDNS()
    {
        await tv.StartTestAsync();
        using var host = new ObservedHost();
        var run = Pairing(host, companionPort: "");

        var first = await run.StartAsync();
        var second = await run.EnterAsync(AppleTvPluginFactory.CompanionPinStepId, AppleTvSimulatorFixture.Pin);
        var finished = await run.EnterAsync(AppleTvPluginFactory.AirPlayPinStepId, AppleTvSimulatorFixture.Pin);

        first.Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step.Id.Should().Be(AppleTvPluginFactory.CompanionPinStepId);
        second.Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step.Id.Should().Be(AppleTvPluginFactory.AirPlayPinStepId);
        var config = PairingRun.ConfigOf(finished);
        config["deviceId"].Should().Be(DeviceId);
        config["name"].Should().Be(tv.Name);
        await using var plugin = Plugin(config, host);
        await plugin.StartAsync(CancellationToken.None);
        (await host.StateAsync(s => s.Online, "a first state")).FriendlyName.Should().Be(tv.Name);
        config["companionCredentials"].Split(':').Should().HaveCount(4);
        config["airPlayCredentials"].Split(':').Should().HaveCount(4).And.NotBeEquivalentTo(config["companionCredentials"].Split(':'));
    }

    [Theory]
    [InlineData("2222", "did not accept")]
    [InlineData("0111", "starts with 0")]
    public async Task A_PIN_that_cannot_work_asks_for_the_new_one_and_that_one_pairs(string pin, string reason)
    {
        await tv.StartTestAsync();
        using var host = new ObservedHost();
        var run = Pairing(host);
        await run.StartAsync();

        var again = await run.EnterAsync(AppleTvPluginFactory.CompanionPinStepId, pin);
        await run.EnterAsync(AppleTvPluginFactory.CompanionPinStepId, AppleTvSimulatorFixture.Pin);
        var airPlayAgain = await run.EnterAsync(AppleTvPluginFactory.AirPlayPinStepId, pin);
        var finished = await run.EnterAsync(AppleTvPluginFactory.AirPlayPinStepId, AppleTvSimulatorFixture.Pin);

        var step = again.Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step;
        step.Id.Should().Be(AppleTvPluginFactory.CompanionPinStepId);
        step.Description.Should().Contain(reason);
        airPlayAgain.Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step.Id.Should().Be(AppleTvPluginFactory.AirPlayPinStepId);
        finished.Should().BeOfType<ConfigFlowResult.Finish>();
    }

    [Fact]
    public async Task An_abandoned_pairing_closes_its_connection()
    {
        await tv.StartTestAsync();
        using var host = new ObservedHost();
        var run = Pairing(host);
        await run.StartAsync();

        await run.AbandonAsync();

        await tv.StateAsync(s => s["companionClients"]!.GetValue<int>() == 0, "no client left");
    }

    [Fact]
    public async Task The_device_offers_its_apps_and_reports_what_plays()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);

        await tv.PlayAsync("example_music", new { paused = true, position = 22, total_time = 49, repeat = "All" });

        var state = await host.StateAsync(s => s.MediaTitle == "music", "the music");
        state.Should().BeEquivalentTo(new
        {
            SourceId = DeviceId, FriendlyName = "Apple TV", IsOn = true, State = "paused", MediaArtist = "artist",
            Position = 22, Duration = 49, Source = "Test app",
        });
        state.Property("appletv.album").Should().Be("album");
        state.Property("appletv.appId").Should().Be(PlayerId);
        state.Property("appletv.repeat").Should().Be("all");
        var descriptor = host.Recorded.CapabilityChanges.Last().Descriptor;
        descriptor.Capabilities.Single(c => c.Key == "mediaplayer.source").AllowedTokens
            .Should().Equal("Music", "Netflix", "Test app", "YouTube");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_series_reports_its_season_and_episode()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);

        await tv.PlayAsync("example_tv", new { title = "Pilot" });

        var state = await host.StateAsync(s => s.MediaTitle == "Pilot", "the episode");
        state.State.Should().Be("playing");
        state.Property("appletv.series").Should().Be("tvshow");
        state.Property("appletv.season").Should().Be("12");
        state.Property("appletv.episode").Should().Be("3");
    }

    [Fact]
    public async Task Loading_reads_as_buffering_and_nothing_playing_as_idle()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);

        await tv.PlayAsync("media_is_loading");
        await host.StateAsync(s => s.State == "buffering", "buffering");
        await tv.PlayAsync("nothing_playing");

        var idle = await host.StateAsync(s => s.State == "idle", "idle");
        idle.MediaTitle.Should().BeNull();
        idle.Source.Should().BeNull();
    }

    [Theory]
    [InlineData("play", "mrp send_command command=Play")]
    [InlineData("pause", "mrp send_command command=Pause")]
    [InlineData("stop", "mrp send_command command=Stop")]
    [InlineData("next", "mrp send_command command=NextTrack")]
    [InlineData("previous", "mrp send_command command=PreviousTrack")]
    public async Task Playback_commands_travel_over_AirPlay(string token, string received)
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);
        await tv.PlayAsync("example_video");

        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Transport(token), CancellationToken.None);

        (await tv.CommandsAsync()).Should().ContainSingle(r => r.StartsWith("mrp send_command", StringComparison.Ordinal))
            .Which.Should().Be(received);
    }

    [Fact]
    public async Task Seeking_shuffle_and_repeat_come_back_as_state()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);
        await tv.PlayAsync("example_music");

        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Position(30), CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "setShuffle", """{"setShuffle":{"shuffle":true} }""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "setRepeat", """{"setRepeat":{"repeat":"track"} }""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "skip", """{"skip":{"direction":"forward"} }""", CancellationToken.None);

        var state = await host.StateAsync(s => s.Position == 45, "the new position");
        state.Property("appletv.shuffle").Should().Be("true");
        state.Property("appletv.repeat").Should().Be("track");
    }

    [Fact]
    public async Task Sleep_wake_and_apps_travel_over_Companion()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);

        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Source("Netflix"), CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Power(false), CancellationToken.None);
        var asleep = (await tv.StateAsync())["poweredOn"]!.GetValue<bool>();
        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Power(true), CancellationToken.None);

        asleep.Should().BeFalse();
        (await tv.CommandsAsync()).Should().Equal(
            "companion _launchapp _bundleID=com.netflix.Netflix", "companion _hidc _hBtS=2 _hidC=12", "companion _hidc _hBtS=2 _hidC=13");
    }

    [Fact]
    public async Task An_Apple_TV_that_falls_asleep_reads_as_off_without_what_played_before()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);
        await tv.PlayAsync("example_music");
        await host.StateAsync(s => s.MediaTitle == "music", "the music");

        await tv.DoAsync("set_system_status", new { status = "Asleep" });

        var off = await host.StateAsync(s => s.IsOn == false, "off");
        off.State.Should().Be("off");
        off.MediaTitle.Should().BeNull();
        off.Volume.Should().BeNull();
        host.Online.Should().BeTrue();
    }

    [Fact]
    public async Task Volume_follows_the_output_that_can_set_it()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);
        await host.StateAsync(s => s.Volume == 10, "the Companion volume");

        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Volume(35), CancellationToken.None);
        await host.StateAsync(s => s.Volume == 35, "the new Companion volume");
        await tv.PlayAsync("change_volume_control", new { available = true });
        await host.StateAsync(s => s.Volume == 50, "the AirPlay volume");
        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Volume(80), CancellationToken.None);
        await host.StateAsync(s => s.Volume == 80, "the new AirPlay volume");

        var seen = await tv.StateAsync();
        seen["companionVolume"]!.GetValue<double>().Should().BeApproximately(35, 0.01);
        seen["mrpVolume"]!.GetValue<double>().Should().BeApproximately(0.8, 0.001);
    }

    [Fact]
    public async Task An_AirPlay_volume_that_does_not_change_is_a_timeout()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);
        await tv.PlayAsync("change_volume_control", new { available = true });
        await host.StateAsync(s => s.Volume == 50, "the AirPlay volume");
        await tv.DoAsync("stick_volume");

        var act = () => plugin.SendDeviceCommandAsync(DeviceId, Commands.Volume(80), CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*no new volume*");
        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Volume(50), CancellationToken.None);
    }

    [Theory]
    [InlineData("CommandFailed", "*CommandFailed*")]
    [InlineData("NoActionableNowPlayingItem", "*nothing that plays takes it now*")]
    public async Task A_command_the_app_does_not_carry_out_fails(string status, string reason)
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);
        await tv.PlayAsync("example_music");
        await tv.DoAsync("answer_commands_with", new { status });

        var act = () => plugin.SendDeviceCommandAsync(DeviceId, Commands.Transport("next"), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(reason);
    }

    [Theory]
    [InlineData("menu", 5, "menu")]
    [InlineData("up", 1, "up")]
    [InlineData("select", 6, "select")]
    [InlineData("home", 7, "home")]
    [InlineData("playPause", 14, "play_pause")]
    [InlineData("controlCenter", 19, "control_center")]
    [InlineData("channelUp", 15, "channel_up")]
    public async Task A_key_goes_down_and_up_again(string key, int code, string button)
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);

        await plugin.SendDeviceCommandAsync(DeviceId, "sendKey", $$"""{"sendKey":"{{key}}"}""", CancellationToken.None);

        (await tv.CommandsAsync()).Should().Equal($"companion _hidc _hBtS=1 _hidC={code}", $"companion _hidc _hBtS=2 _hidC={code}");
        (await tv.StateAsync())["latestCompanionButton"]!.GetValue<string>().Should().Be(button);
    }

    [Fact]
    public async Task Text_goes_into_the_focused_field_and_nowhere_else()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);
        var unfocused = () => plugin.SendDeviceCommandAsync(DeviceId, "setText", """{"setText":{"text":"lost"} }""", CancellationToken.None);
        await unfocused.Should().ThrowAsync<InvalidOperationException>().WithMessage(AppleTvRawCommand.NoTextField);

        await tv.DoAsync("set_keyboard", new { focused = false, text = "old" });
        await tv.DoAsync("set_keyboard", new { focused = true, text = "old" });
        await host.StateAsync(s => s.Property("appletv.keyboardFocused") == "true", "the focused field");
        await plugin.SendDeviceCommandAsync(DeviceId, "setText", """{"setText":{"text":"new"} }""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "appendText", """{"appendText":{"text":" film"} }""", CancellationToken.None);

        await tv.StateAsync(s => s["keyboardText"]?.GetValue<string>() == "new film", "the text");
    }

    [Fact]
    public async Task Without_the_AirPlay_pairing_playback_travels_over_Companion()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host, nowPlaying: false);

        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Transport("pause"), CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "skip", """{"skip":{"direction":"backward"} }""", CancellationToken.None);
        var seek = () => plugin.SendDeviceCommandAsync(DeviceId, Commands.Position(10), CancellationToken.None);

        (await tv.CommandsAsync()).Should().Equal("companion _mcc _mcc=2", "companion _mcc _mcc=7 _skpS=-10.0");
        await seek.Should().ThrowAsync<InvalidOperationException>().WithMessage(AppleTvPlugin.NeedsAirPlay);
        host.State!.State.Should().Be("on");
        (await tv.StateAsync())["mrpClients"]!.GetValue<int>().Should().Be(0);
        host.Recorded.CapabilityChanges.Last().Descriptor.Capabilities.Should().NotContain(c => c.Key == "mediaplayer.position");
    }

    [Fact]
    public async Task A_lost_connection_goes_offline_and_comes_back()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);

        await tv.DoAsync("drop_connections");

        await host.Signal.UntilAsync(
            () => host.Recorded.AvailabilityChanges.Select(a => a.Online).SequenceEqual([true, false, true]), "offline and online again");
        await tv.PlayAsync("example_music");
        await host.StateAsync(s => s.MediaTitle == "music", "the music after reconnecting");
    }

    [Fact]
    public async Task A_refused_pairing_raises_a_problem_until_the_Apple_TV_accepts_it_again()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host);

        await tv.DoAsync("refuse_pairing", new { refuse = true });
        await tv.DoAsync("drop_connections");
        await host.Signal.UntilAsync(() => host.Issues.OpenIssues.ContainsKey(AppleTvPlugin.PairingRefusedIssue), "the problem");
        var health = plugin.GetHealth();
        await tv.DoAsync("refuse_pairing", new { refuse = false });
        await host.OnlineAsync(true);

        health.Status.Should().Be(PluginHealthStatus.Unhealthy);
        host.Issues.OpenIssues.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_that_nothing_takes_fails()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host, nowPlaying: false);
        await tv.DoAsync("drop_connections");
        await tv.DoAsync("refuse_pairing", new { refuse = true });
        await host.OnlineAsync(false);

        var act = () => plugin.SendDeviceCommandAsync(DeviceId, Commands.Transport("play"), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
    }

    [Fact]
    public async Task Stopping_closes_every_connection_and_logs_no_secret()
    {
        await tv.StartTestAsync();
        using var host = new ObservedHost();
        var config = await PairAsync(host);
        await using var plugin = Plugin(config, host);
        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(true);

        await plugin.StopAsync(CancellationToken.None);

        await tv.StateAsync(s => s["companionClients"]!.GetValue<int>() == 0 && s["mrpClients"]!.GetValue<int>() == 0, "no client left");
        var secrets = config["companionCredentials"].Split(':').Concat(config["airPlayCredentials"].Split(':')).Distinct();
        host.LogLines.Should().NotContain(line => secrets.Any(line.Contains));
    }

    [Fact]
    public async Task The_built_plugin_loads_in_its_own_load_context_and_connects()
    {
        await tv.StartTestAsync();
        using var host = new ObservedHost();
        var config = await PairAsync(host);
        await using var harness = new PluginHarness();

        var plugin = await harness.StartAsync(typeof(AppleTvPluginFactory).Assembly.Location, config, host);

        await tv.PlayAsync("example_video", new { title = "film" });
        var state = await host.StateAsync(s => s.MediaTitle == "film", "the film");
        state.State.Should().Be("paused");
        plugin.Should().BeAssignableTo<IInputPlugin>().Which.SupportsTypedCommands.Should().BeTrue();
    }
}
