using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.AndroidTvRemote.Simulator;
using Reeve.Plugins.AndroidTvRemote.Tests.Support;
using Xunit;

namespace Reeve.Plugins.AndroidTvRemote.Tests;

public sealed class PluginStateAndCommandTests
{
    [Fact]
    public async Task The_state_is_what_the_TV_tells()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await tv.SetVolumeAsync(30, true);
        await tv.OpenAppAsync("com.example.radio");
        var on = await host.StateAsync(s => s.AppId() == "com.example.radio", "the app");
        await tv.SwitchAsync(false);
        var off = await host.StateAsync(s => s.IsOn is false, "the TV off");

        on.Should().Match<MediaPlayerDevice>(s => s.IsOn == true && s.Volume == 50 && s.IsMuted == true && s.Source == "Radio");
        off.Should().Match<MediaPlayerDevice>(s => s.State == MediaPlayerStateTokens.Off && s.Volume == null && s.Source == null);
        host.Online.Should().BeTrue();
    }

    [Theory]
    [InlineData(639ul, 615ul)]
    [InlineData(623ul, 615ul)]
    [InlineData(66ul, 66ul)]
    public async Task The_plugin_agrees_only_on_features_the_TV_offers(ulong offered, ulong agreed)
    {
        await using var tv = new SimulatedTv(new SimulatedTvOptions { Features = offered });
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        tv.AnsweredFeatures.Should().Be(agreed);
    }

    [Fact]
    public async Task Without_the_current_app_the_plugin_is_no_keyboard_and_a_launch_is_not_confirmed()
    {
        await using var tv = new SimulatedTv { IgnoresCommands = true };
        using var host = new ObservedHost();
        var config = await Tv.ConfigAsync(tv);
        config[AndroidTvRemoteSettings.CurrentAppKey] = "false";
        await using var plugin = Tv.Plugin(host, tv, config);
        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(_ => true, "a first state");

        await plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Source("Radio"), CancellationToken.None);

        await tv.UntilAsync(t => t.Links.Count == 1, "the link");
        tv.AnsweredFeatures.Should().Be(611);
        host.State!.AppId().Should().BeNull();
    }

    [Fact]
    public async Task Power_presses_the_key_only_when_the_TV_is_not_there_yet()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Power(true), CancellationToken.None);
        var pressedWhileOn = tv.Keys.Count;
        await plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Power(false), CancellationToken.None);

        pressedWhileOn.Should().Be(0);
        tv.Keys.Should().Equal(new PressedKey(26, 3));
        tv.IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task A_power_command_waits_for_the_report_of_a_slow_TV()
    {
        await using var tv = new SimulatedTv { IgnoresCommands = true };
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        var command = plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Power(false), CancellationToken.None);
        await tv.UntilAsync(t => t.Keys.Count == 1, "the key");
        await tv.SetVolumeAsync(11, false);
        await host.StateAsync(s => s.Volume == 18, "another report");
        var early = command.IsCompleted;
        await tv.SwitchAsync(false);
        await command;

        early.Should().BeFalse();
    }

    [Theory]
    [InlineData(50, 30, 20)]
    [InlineData(0, 0, 10)]
    [InlineData(100, 60, 50)]
    [InlineData(17, 10, 0)]
    public async Task The_volume_is_stepped_until_the_TV_tells_the_wanted_level(double percent, int level, int presses)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Volume(percent), CancellationToken.None);

        tv.Level.Should().Be(level);
        tv.Keys.Should().HaveCount(presses);
    }

    [Fact]
    public async Task A_TV_that_moves_two_levels_a_press_ends_at_the_first_level_past_the_target()
    {
        await using var tv = new SimulatedTv { LevelPerPress = 2 };
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Volume(25), CancellationToken.None);

        tv.Level.Should().Be(16);
        tv.Keys.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_volume_that_does_not_move_stops_the_command()
    {
        await using var tv = new SimulatedTv { LevelPerPress = 0 };
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        var act = () => plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Volume(80), CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*stopped at 10 of 60*");
        tv.Keys.Should().HaveCount(3);
    }

    [Fact]
    public async Task Mute_is_pressed_once_and_confirmed()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Mute(true), CancellationToken.None);
        await plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Mute(true), CancellationToken.None);

        tv.IsMuted.Should().BeTrue();
        tv.Keys.Should().Equal(new PressedKey(164, 3));
    }

    [Fact]
    public async Task A_TV_without_a_volume_of_its_own_declares_none_and_refuses_to_set_it()
    {
        await using var tv = new SimulatedTv { MaxLevel = 0 };
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        var act = () => plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Command(
            DeviceCommandValue.Toggle(AndroidTvRemoteDeviceModel.IsOnKey, false),
            DeviceCommandValue.Number(AndroidTvRemoteDeviceModel.VolumeKey, 20)), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not tell its volume*");
        tv.Keys.Should().BeEmpty();
        host.State!.Volume.Should().BeNull();
        host.Recorded.CapabilityChanges.Should().ContainSingle().Which.Descriptor.Capabilities
            .Should().NotContain(c => c.Key == AndroidTvRemoteDeviceModel.VolumeKey || c.Key == AndroidTvRemoteDeviceModel.IsMutedKey);
    }

    [Fact]
    public async Task A_volume_that_appears_later_is_declared_and_stays_declared()
    {
        await using var tv = new SimulatedTv { KeepsVolumeToItself = true };
        using var host = new ObservedHost();
        await using var plugin = Tv.Plugin(host, tv, await Tv.ConfigAsync(tv), links: Tv.Links with { FirstVolume = TimeSpan.FromMilliseconds(1) });
        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(_ => true, "a first state");

        await tv.SetVolumeAsync(6, false);
        await host.StateAsync(s => s.Volume == 10, "the volume");
        tv.MaxLevel = 0;
        await tv.SetVolumeAsync(0, false);
        await host.StateAsync(s => s.Volume is null, "no volume");

        host.Recorded.CapabilityChanges.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("Video", "https://video.example/title", "com.example.video")]
    [InlineData("Radio", "market://launch?id=com.example.radio", "com.example.radio")]
    public async Task Choosing_a_source_opens_the_app_and_waits_until_the_TV_shows_it(string source, string link, string app)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Source(source), CancellationToken.None);

        tv.Links.Should().Equal(link);
        tv.App.Should().Be(app);
        (await host.StateAsync(s => s.AppId() == app, "the app")).Source.Should().Be(source);
    }

    [Theory]
    [InlineData("""{"launch":"Video"}""", "https://video.example/title")]
    [InlineData("""{"launch":"com.example.video"}""", "https://video.example/title")]
    [InlineData("""{"launch":{"app":"com.example.other"}}""", "market://launch?id=com.example.other")]
    [InlineData("""{"launch":{"app":"vnd.example://title/7"}}""", "vnd.example://title/7")]
    public async Task Launch_takes_a_name_a_package_or_a_link(string payload, string link)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await plugin.SendDeviceCommandAsync(Tv.DeviceId, "launch", payload, CancellationToken.None);

        await tv.UntilAsync(t => t.Links.Count == 1, "the link");
        tv.Links.Should().Equal(link);
    }

    [Theory]
    [InlineData("play", 126)]
    [InlineData("pause", 127)]
    [InlineData("stop", 86)]
    [InlineData("next", 87)]
    [InlineData("previous", 88)]
    public async Task Playback_presses_the_media_key(string token, int key)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Transport(token), CancellationToken.None);

        await tv.UntilAsync(t => t.Keys.Count == 1, "the key");
        tv.Keys.Should().Equal(new PressedKey(key, 3));
    }

    [Fact]
    public async Task Raw_keys_are_pressed_in_order_and_a_held_key_goes_down_and_up()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await plugin.SendDeviceCommandAsync(Tv.DeviceId, "sendKey", """{"sendKey":{"keys":["1","2","channelUp"]}}""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(Tv.DeviceId, "sendKey", """{"sendKey":{"key":"home","hold":true}}""", CancellationToken.None);

        await tv.UntilAsync(t => t.Keys.Count == 5, "five keys");
        tv.Keys.Should().Equal(new PressedKey(8, 3), new PressedKey(9, 3), new PressedKey(166, 3), new PressedKey(3, 1), new PressedKey(3, 2));
    }

    [Fact]
    public async Task A_held_key_is_released_when_its_caller_gives_up()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv, Tv.Long with { Hold = TimeSpan.FromHours(1) });
        using var caller = new CancellationTokenSource();
        var command = plugin.SendDeviceCommandAsync(Tv.DeviceId, "sendKey", """{"sendKey":{"key":"up","hold":true}}""", caller.Token);
        await tv.UntilAsync(t => t.Keys.Count == 1, "the key down");

        await caller.CancelAsync();

        await command.Awaiting(c => c).Should().ThrowAsync<TimeoutException>();
        await tv.UntilAsync(t => t.Keys.Count == 2, "the key up");
        tv.Keys[^1].Should().Be(new PressedKey(19, 2));
    }

    [Theory]
    [InlineData("sendKey", "{}")]
    [InlineData("sendKey", """{"key":"home"}""")]
    [InlineData("sendKey", """{"sendKey":"KEYCODE_HOME"}""")]
    [InlineData("sendKey", """{"sendKey":{}}""")]
    [InlineData("sendKey", """{"sendKey":7}""")]
    [InlineData("sendKey", """{"sendKey":{"keys":[]}}""")]
    [InlineData("sendKey", """{"sendKey":{"keys":["up",5]}}""")]
    [InlineData("sendKey", """{"sendKey":{"keys":["up","down"],"hold":true}}""")]
    [InlineData("sendKey", """{"sendKey":"up","sendKey":"down"}""")]
    [InlineData("sendKey", """{"sendKey":{"key":"up","key":"down"}}""")]
    [InlineData("sendKey", "not json")]
    [InlineData("launch", """{"app":"com.example.video"}""")]
    [InlineData("launch", """{"launch":"two words"}""")]
    [InlineData("launch", """{"launch":"file:///etc/passwd"}""")]
    [InlineData("launch", """{"launch":7}""")]
    public async Task A_wrong_payload_is_refused_and_nothing_is_sent(string name, string payload)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        var act = () => plugin.SendDeviceCommandAsync(Tv.DeviceId, name, payload, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        tv.Keys.Should().BeEmpty();
        tv.Links.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"sendKey":"home"}""")]
    [InlineData("""{"sendKey":{"key":"home"}}""")]
    public async Task A_key_is_pressed_whether_it_is_sent_as_text_or_as_an_object(string payload)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await plugin.SendDeviceCommandAsync(Tv.DeviceId, "sendKey", payload, CancellationToken.None);

        await tv.UntilAsync(t => t.Keys.Count == 1, "the key");
        tv.Keys.Should().Equal(new PressedKey(3, 3));
    }

    [Fact]
    public async Task Every_raw_command_is_declared_controllable_published_writable_and_accepted()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);
        var values = new Dictionary<string, string> { ["sendKey"] = "home", ["launch"] = "com.example.radio" };

        var declared = host.Recorded.Discovered.OfType<DiscoveredMediaPlayerDevice>().Last().UnmappedProperties!
            .Where(p => p.IsControllable).Select(p => p.Key);
        var published = host.State!.UnmappedProperties!.Where(p => p.Writable).Select(p => p.Key);

        declared.Should().BeEquivalentTo(values.Keys);
        published.Should().BeEquivalentTo(values.Keys);
        AndroidTvRemoteRawCommand.Properties.Select(p => p.Key).Should().BeEquivalentTo(values.Keys);
        foreach (var (name, value) in values)
        {
            await plugin.SendDeviceCommandAsync(Tv.DeviceId, name, $$"""{"{{name}}":"{{value}}"}""", CancellationToken.None);
        }

        await tv.UntilAsync(t => t.Keys.Count == 1 && t.Links.Count == 1, "the key and the link");
        tv.Keys.Should().Equal(new PressedKey(3, 3));
        tv.Links.Should().Equal("market://launch?id=com.example.radio");
    }

    [Fact]
    public async Task In_standby_the_raw_commands_stay_writable_and_only_a_key_goes_out()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);
        await tv.SwitchAsync(false);

        var off = await host.StateAsync(s => s.IsOn is false, "the TV off");
        var launch = () => plugin.SendDeviceCommandAsync(Tv.DeviceId, "launch", """{"launch":"com.example.radio"}""", CancellationToken.None);
        await launch.Should().ThrowAsync<InvalidOperationException>().WithMessage("*standby*not sent*");
        await plugin.SendDeviceCommandAsync(Tv.DeviceId, "sendKey", """{"sendKey":"wakeUp"}""", CancellationToken.None);

        off.UnmappedProperties!.Where(p => p.Writable).Select(p => p.Key).Should().BeEquivalentTo("sendKey", "launch");
        await tv.UntilAsync(t => t.Keys.Count == 1, "the key");
        tv.Keys.Should().Equal(new PressedKey(224, 3));
        tv.Links.Should().BeEmpty();
    }

    public static TheoryData<string, string, string> HostileValues()
    {
        var huge = new string('x', 5000);
        var many = string.Join(',', Enumerable.Repeat($"\"{huge}\"", 32));
        return new()
        {
            { "sendKey", $$"""{"sendKey":"{{huge}}"}""", "*Not a key of sendKey: 'xxx*README*" },
            { "sendKey", """{"sendKey":{"keys":[""" + many + "]}}", "*and 29 more*README*" },
            { "sendKey", """{"sendKey":""}""", "*needs a key name*README*" },
            { "launch", $$"""{"launch":"{{huge}}"}""", "*names an app*" },
            { huge, "{}", "*raw commands*" },
        };
    }

    [Theory]
    [MemberData(nameof(HostileValues), DisableDiscoveryEnumeration = true)]
    public async Task A_refusal_stays_short_enough_to_be_stored(string name, string payload, string message)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        var act = () => plugin.SendDeviceCommandAsync(Tv.DeviceId, name, payload, CancellationToken.None);

        var refused = (await act.Should().ThrowAsync<Exception>().WithMessage(message)).Which;
        refused.Message.Length.Should().BeLessThan(500);
    }

    [Fact]
    public async Task A_refused_source_name_is_quoted_shortened()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        var act = () => plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Source(new string('x', 5000)), CancellationToken.None);

        var refused = (await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("No app named 'xxx*")).Which;
        refused.Message.Length.Should().BeLessThan(500);
    }

    [Fact]
    public async Task Several_raw_properties_at_once_are_refused()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        var act = () => plugin.SendDeviceCommandAsync(
            Tv.DeviceId, "composite", """{"sendKey":"home","launch":"com.example.radio"}""", CancellationToken.None);

        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*one raw property at a time*");
        tv.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task Unknown_commands_apps_and_devices_are_refused()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        await plugin.Awaiting(p => p.SendDeviceCommandAsync(Tv.DeviceId, "reboot", "{}", CancellationToken.None)).Should().ThrowAsync<NotSupportedException>();
        await plugin.Awaiting(p => p.SendDeviceCommandAsync("tv-2", Tv.Power(true), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*tv-2*");
        await plugin.Awaiting(p => p.SendDeviceCommandAsync(Tv.DeviceId, Tv.Source("Chess"), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*Chess*");
        await plugin.Awaiting(p => p.SendDeviceCommandAsync(Tv.DeviceId, Tv.Command(), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*no value*");
        tv.Keys.Should().BeEmpty();
    }

    public static TheoryData<string> ConfirmedCommands => ["power", "mute", "volume", "app"];

    private static DeviceCommand Named(string name) => name switch
    {
        "power" => Tv.Power(false),
        "mute" => Tv.Mute(true),
        "volume" => Tv.Volume(50),
        _ => Tv.Source("Radio"),
    };

    [Theory]
    [MemberData(nameof(ConfirmedCommands))]
    public async Task A_command_the_TV_does_not_act_on_is_not_reported_as_done(string name)
    {
        await using var tv = new SimulatedTv { IgnoresCommands = true };
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv, Tv.Short);

        var act = () => plugin.SendDeviceCommandAsync(Tv.DeviceId, Named(name), CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*did not report*may have been carried out*");
    }

    [Theory]
    [MemberData(nameof(ConfirmedCommands))]
    public async Task A_command_the_TV_answers_with_an_error_fails_as_refused(string name)
    {
        await using var tv = new SimulatedTv { RefusesCommands = true };
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        var act = () => plugin.SendDeviceCommandAsync(Tv.DeviceId, Named(name), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*answered with an error*");
    }

    private static async Task<AndroidTvRemotePlugin> InStandbyAsync(ObservedHost host, SimulatedTv tv, AndroidTvRemoteCommandTimes? times = null)
    {
        var plugin = await Tv.StartedAsync(host, tv, times);
        await tv.OpenAppAsync("com.example.video");
        await host.StateAsync(s => s.Source == "Video", "the app");
        await tv.SwitchAsync(false);
        await host.StateAsync(s => s.IsOn is false, "the TV off");
        return plugin;
    }

    private static DeviceCommand OnAnd(DeviceCommandValue value) =>
        Tv.Command(DeviceCommandValue.Toggle(AndroidTvRemoteDeviceModel.IsOnKey, true), value);

    [Fact]
    public async Task An_app_that_was_open_before_standby_does_not_count_as_opened_after_it()
    {
        await using var tv = new SimulatedTv { IgnoresLinks = true };
        using var host = new ObservedHost();
        await using var plugin = await InStandbyAsync(host, tv, Tv.Long with { Launch = TimeSpan.FromMilliseconds(20) });

        var act = () => plugin.SendDeviceCommandAsync(
            Tv.DeviceId, OnAnd(DeviceCommandValue.OpenEnum(AndroidTvRemoteDeviceModel.SourceKey, "Video")), CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*did not report that the app is open*");
        tv.IsOn.Should().BeTrue();
        host.State!.AppId().Should().BeNull();
    }

    [Theory]
    [InlineData("app")]
    [InlineData("link")]
    [InlineData("volume")]
    [InlineData("mute")]
    public async Task In_standby_a_command_that_needs_the_TV_on_is_refused_and_not_sent(string name)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await InStandbyAsync(host, tv);

        var act = () => name switch
        {
            "app" => plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Source("Video"), CancellationToken.None),
            "link" => plugin.SendDeviceCommandAsync(Tv.DeviceId, "launch", """{"launch":"https://video.example/title"}""", CancellationToken.None),
            "volume" => plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Volume(17), CancellationToken.None),
            _ => plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Mute(false), CancellationToken.None),
        };

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*standby*not sent*");
        tv.Keys.Should().BeEmpty();
        tv.Links.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Mute_after_standby_follows_what_the_TV_tells_then_and_not_what_it_told_before(bool wanted, bool mutedNow)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await tv.SetVolumeAsync(10, wanted);
        await using var plugin = await InStandbyAsync(host, tv);
        tv.ChangeQuietly(10, mutedNow);

        await plugin.SendDeviceCommandAsync(
            Tv.DeviceId, OnAnd(DeviceCommandValue.Toggle(AndroidTvRemoteDeviceModel.IsMutedKey, wanted)), CancellationToken.None);

        tv.IsMuted.Should().Be(wanted);
    }

    [Theory]
    [InlineData(40, 10)]
    [InlineData(5, 10)]
    [InlineData(10, 10)]
    [InlineData(0, 0)]
    [InlineData(60, 60)]
    [InlineData(20, 0)]
    public async Task The_volume_after_standby_follows_what_the_TV_tells_then_and_not_what_it_told_before(int levelNow, int wanted)
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await tv.SetVolumeAsync(wanted, false);
        await using var plugin = await InStandbyAsync(host, tv);
        tv.ChangeQuietly(levelNow, false);

        await plugin.SendDeviceCommandAsync(
            Tv.DeviceId, OnAnd(DeviceCommandValue.Number(AndroidTvRemoteDeviceModel.VolumeKey, wanted * 100.0 / 60)), CancellationToken.None);

        tv.Level.Should().Be(wanted);
    }

    [Fact]
    public async Task An_error_that_belongs_to_an_earlier_key_does_not_fail_a_command_the_TV_carries_out()
    {
        await using var tv = new SimulatedTv { IgnoresCommands = true };
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv, Tv.Long with { AfterAnError = TimeSpan.FromMinutes(5) });
        var command = plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Power(false), CancellationToken.None);
        await tv.UntilAsync(t => t.Keys.Count == 1, "the key");

        await tv.TellAsync(TvBytes.Block(3, TvBytes.Number(1, 1)));
        await tv.SwitchAsync(false);

        await command;
    }

    [Fact]
    public async Task A_volume_the_TV_stops_telling_in_the_middle_leaves_the_outcome_open()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);
        tv.BeforeKey = _ =>
        {
            if (tv.Keys.Count == 3) tv.MaxLevel = 0;
            return Task.CompletedTask;
        };

        var act = () => plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Volume(80), CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*stopped telling its volume*");
    }

    [Fact]
    public async Task A_command_whose_connection_is_gone_between_two_keys_may_have_been_carried_out()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        var clock = new ManualTimeProvider();
        await using var plugin = Tv.Plugin(
            host, tv, await Tv.ConfigAsync(tv), Tv.Patient, Tv.Long with { BetweenKeys = TimeSpan.FromHours(20) }, clock: clock);
        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(_ => true, "a first state");
        var command = plugin.SendDeviceCommandAsync(Tv.DeviceId, "sendKey", """{"sendKey":{"keys":["1","2"]}}""", CancellationToken.None);
        await clock.WhenArmedWithinAsync(TimeSpan.FromHours(20), TimeSpan.FromHours(20));
        tv.CloseRemotes();
        await host.OnlineAsync(false);

        clock.Advance(TimeSpan.FromHours(20));

        await command.Awaiting(c => c).Should().ThrowAsync<TimeoutException>().WithMessage("*may have been carried out*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_held_key_is_released_before_the_connection_is_closed(bool stops)
    {
        await using var tv = new SimulatedTv();
        var shared = new SharedOwnership();
        using var host = new ObservedHost();
        await using var plugin = Tv.Plugin(
            host.With<IPluginConnectionOwnership>(shared.ForReplica()), tv, await Tv.ConfigAsync(tv), Tv.Patient, Tv.Long with { Hold = TimeSpan.FromHours(1) });
        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(_ => true, "a first state");
        var command = plugin.SendDeviceCommandAsync(Tv.DeviceId, "sendKey", """{"sendKey":{"key":"volumeUp","hold":true}}""", CancellationToken.None);
        await tv.UntilAsync(t => t.Keys.Count == 1, "the key down");

        if (stops) await plugin.StopAsync(CancellationToken.None);
        else shared.Fence(Tv.DeviceId);
        await tv.UntilAsync(t => t.OpenRemotes == 0, "the connection closed");

        tv.Keys.Should().Equal(new PressedKey(24, 1), new PressedKey(24, 2));
        if (stops) await command.Awaiting(c => c).Should().ThrowAsync<TimeoutException>();
        await plugin.StopAsync(CancellationToken.None);
        await command.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
    }

    [Theory]
    [MemberData(nameof(ConfirmedCommands))]
    public async Task A_connection_that_ends_in_the_middle_of_a_command_leaves_its_outcome_open(string name)
    {
        await using var tv = new SimulatedTv { IgnoresCommands = true };
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);
        var command = plugin.SendDeviceCommandAsync(Tv.DeviceId, Named(name), CancellationToken.None);
        await tv.UntilAsync(t => t.Keys.Count + t.Links.Count == 1, "the command");

        tv.CloseRemotes();

        await command.Awaiting(c => c).Should().ThrowAsync<TimeoutException>().WithMessage("*may have been carried out*");
    }

    [Theory]
    [InlineData(4ul, "keys")]
    [InlineData(2ul, "open apps")]
    public async Task A_TV_that_does_not_offer_a_feature_refuses_the_command_before_anything_is_sent(ulong features, string named)
    {
        await using var tv = new SimulatedTv(new SimulatedTvOptions { Features = features });
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        var act = () => plugin.SendDeviceCommandAsync(Tv.DeviceId, features == 4 ? Tv.Power(false) : Tv.Source("Radio"), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{named}*");
        tv.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stopped_plugin_cuts_off_the_running_command_and_does_not_send_the_waiting_one()
    {
        await using var tv = new SimulatedTv { IgnoresCommands = true };
        using var host = new ObservedHost();
        var plugin = await Tv.StartedAsync(host, tv);
        var running = plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Power(false), CancellationToken.None);
        await tv.UntilAsync(t => t.Keys.Count == 1, "the key");
        var waiting = Enumerable.Range(0, 20).Select(_ => plugin.SendDeviceCommandAsync(Tv.DeviceId, Tv.Mute(true), CancellationToken.None)).ToList();

        await plugin.DisposeAsync();
        await plugin.DisposeAsync();
        await plugin.StopAsync(CancellationToken.None);

        await running.Awaiting(r => r).Should().ThrowAsync<TimeoutException>().WithMessage("*may have been carried out*");
        foreach (var command in waiting) await command.Awaiting(c => c).Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        tv.Keys.Should().ContainSingle();
        await plugin.Awaiting(p => p.SendDeviceCommandAsync(Tv.DeviceId, Tv.Power(true), CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*not running*");
        await tv.UntilAsync(t => t.OpenRemotes == 0, "the connection closed");
    }

    [Fact]
    public async Task Neither_the_log_nor_the_diagnostics_nor_the_health_carry_the_pairing()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        var config = await Tv.ConfigAsync(tv);
        await using var plugin = Tv.Plugin(host, tv, config);
        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(_ => true, "a first state");
        tv.ForgetClients();
        await Tv.UntilHealthAsync(plugin, h => h.Status == PluginHealthStatus.Unhealthy);

        var said = string.Join('\n', [.. host.LogLines, plugin.GetHealth().Message!, .. (await plugin.CollectAsync(CancellationToken.None)).Values.Select(v => $"{v}")]);

        said.Should().NotContain(config[AndroidTvRemoteSettings.CertificateKey][..40]);
    }
}
