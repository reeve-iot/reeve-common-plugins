using System.Net;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.DLNA.Tests;
using Xunit;

namespace Reeve.Plugins.DenonAvr.Tests;

public class DenonAvrCommandTests
{
    private static async Task<IReadOnlyList<string>> SentAsync(
        ScriptedReceiver receiver, string sourceId, params DeviceCommandValue[] values)
    {
        var (plugin, _) = await TestHost.StartAsync(receiver, ("Zone2", "true"));
        await using var _1 = plugin;
        receiver.ForgetRequests();
        await plugin.SendDeviceCommandAsync(sourceId, new DeviceCommand(DeviceType.MediaPlayer, values), default);
        return receiver.Requests.Where(r => r.PathAndQuery.Contains("formiPhoneApp", StringComparison.Ordinal))
            .Select(r => r.PathAndQuery).ToArray();
    }

    [Fact]
    public async Task Power_volume_and_mute_go_to_the_zone_they_were_sent_for()
    {
        (await SentAsync(new ScriptedReceiver(), "main", DeviceCommandValue.Toggle("mediaplayer.isOn", false)))
            .Should().Equal("/goform/formiPhoneAppPower.xml?1+PowerStandby");
        (await SentAsync(new ScriptedReceiver(), "zone2", DeviceCommandValue.Toggle("mediaplayer.isOn", true)))
            .Should().Equal("/goform/formiPhoneAppPower.xml?2+PowerOn");
        (await SentAsync(new ScriptedReceiver(), "main", DeviceCommandValue.Number("mediaplayer.volume", 45)))
            .Should().Equal("/goform/formiPhoneAppVolume.xml?1+-35.0");
        (await SentAsync(new ScriptedReceiver { Zone2On = true }, "zone2", DeviceCommandValue.Number("mediaplayer.volume", 100)))
            .Should().Equal("/goform/formiPhoneAppVolume.xml?2+18.0");
        (await SentAsync(new ScriptedReceiver { Zone2On = true }, "zone2", DeviceCommandValue.Toggle("mediaplayer.isMuted", true)))
            .Should().Equal("/goform/formiPhoneAppMute.xml?2+MuteOn");
    }

    [Fact]
    public async Task A_source_is_selected_by_the_name_the_receiver_shows()
    {
        (await SentAsync(new ScriptedReceiver(), "main", DeviceCommandValue.OpenEnum("mediaplayer.source", "Projector")))
            .Should().Equal("/goform/formiPhoneAppDirect.xml?SIBD");
        (await SentAsync(new ScriptedReceiver { Zone2On = true }, "zone2", DeviceCommandValue.OpenEnum("mediaplayer.source", "HEOS Music")))
            .Should().Equal("/goform/formiPhoneAppDirect.xml?Z2NET");
    }

    [Fact]
    public async Task A_sound_mode_is_selected_in_the_main_zone_only()
    {
        (await SentAsync(new ScriptedReceiver(), "main", DeviceCommandValue.OpenEnum("mediaplayer.soundMode", "dolby digital")))
            .Should().Equal("/goform/formiPhoneAppDirect.xml?MSDOLBY DIGITAL");

        var act = () => SentAsync(new ScriptedReceiver(), "zone2", DeviceCommandValue.OpenEnum("mediaplayer.soundMode", "MOVIE"));
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*main zone*");
    }

    [Fact]
    public async Task Leaving_all_zone_stereo_turns_it_off_before_the_new_mode()
    {
        var receiver = new ScriptedReceiver { SoundMode = "All Zone Stereo" };

        (await SentAsync(receiver, "main", DeviceCommandValue.OpenEnum("mediaplayer.soundMode", "STEREO")))
            .Should().Equal("/goform/formiPhoneAppDirect.xml?MNZST OFF", "/goform/formiPhoneAppDirect.xml?MSSTEREO");
        (await SentAsync(new ScriptedReceiver(), "main", DeviceCommandValue.OpenEnum("mediaplayer.soundMode", "ALL ZONE STEREO")))
            .Should().Equal("/goform/formiPhoneAppDirect.xml?MNZST ON");
    }

    private static Task SelectAsync(ScriptedReceiver receiver, string mode) =>
        SentAsync(receiver, "main", DeviceCommandValue.OpenEnum("mediaplayer.soundMode", mode));

    [Theory]
    [InlineData("SUPER STADIUM", "Stereo")]
    [InlineData("CLASSIC CONCERT", "Stereo")]
    [InlineData("WIDE SCREEN", "Stereo")]
    [InlineData("AURO3D", "Dolby Surround")]
    [InlineData("AURO2DSURR", "Dolby Surround")]
    [InlineData("STEREO", "MCH STEREO")]
    [InlineData("DOLBY DIGITAL", "DTS Surround")]
    public async Task A_sound_mode_the_receiver_ignores_fails_and_names_the_mode(string mode, string reported)
    {
        var receiver = new ScriptedReceiver { SoundMode = reported };
        receiver.IgnoredSoundModes.Add(mode);

        var act = () => SelectAsync(receiver, mode);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*did not switch to the sound mode '{mode}'*'{reported}'*");
    }

    [Theory]
    [InlineData("AUTO", "Stereo")]
    [InlineData("STANDARD", "Dolby Surround")]
    [InlineData("MOVIE", "Stereo")]
    [InlineData("MUSIC", "Stereo")]
    [InlineData("GAME", "Stereo")]
    [InlineData("ALL ZONE STEREO", "Stereo")]
    [InlineData("DOLBY DIGITAL", "DOLBY D+PL2X C")]
    [InlineData("DTS SURROUND", "DTS NEO:6 M")]
    [InlineData("VIRTUAL", "MULTI IN + VIRTUAL:X")]
    [InlineData("DIRECT", "MULTI CH DIRECT")]
    [InlineData("PURE DIRECT", "MULTI CH PURE D")]
    [InlineData("MCH STEREO", "MULTI CH STEREO")]
    [InlineData("SUPER STADIUM", "SUPER STADIUM")]
    [InlineData("DOLBY DIGITAL", "DTS HD+DSUR")]
    [InlineData("DOLBY DIGITAL", "DTS-HD + DSUR")]
    [InlineData("DOLBY DIGITAL", "DTS+DSUR")]
    [InlineData("DTS SURROUND", "DOLBY D + NEURAL:X")]
    [InlineData("DTS SURROUND", "DOLBY AUDIO-DD+ +NERUAL:X")]
    [InlineData("DTS SURROUND", "DOLBY D+NEO:X M")]
    [InlineData("DTS SURROUND", "MULTI IN + VIRTUAL:X")]
    public async Task A_report_that_stays_the_same_is_accepted_where_it_proves_no_refusal(string mode, string reported)
    {
        var receiver = new ScriptedReceiver { SoundMode = reported };
        receiver.IgnoredSoundModes.Add(mode);

        var act = () => SelectAsync(receiver, mode);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_sound_mode_reported_under_another_name_is_accepted_when_the_report_changed()
    {
        var receiver = new ScriptedReceiver { SoundMode = "Stereo" };
        receiver.IgnoredSoundModes.Add("MATRIX");
        receiver.Intercept = (request, _) =>
        {
            if (request.PathAndQuery.EndsWith("MSMATRIX", StringComparison.Ordinal)) receiver.SoundMode = "Neural";
            return Task.FromResult<HttpResponseMessage?>(null);
        };

        var act = () => SelectAsync(receiver, "MATRIX");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_receiver_that_switches_a_moment_later_is_waited_for()
    {
        var receiver = new ScriptedReceiver { SoundMode = "Stereo" };
        receiver.IgnoredSoundModes.Add("ROCK ARENA");
        var (plugin, _) = await TestHost.StartAsync(receiver, TimeSpan.FromMinutes(1));
        await using var _1 = plugin;
        var readsAfterSelect = -1;
        receiver.Intercept = (request, _) =>
        {
            if (request.PathAndQuery.EndsWith("MSROCK ARENA", StringComparison.Ordinal)) readsAfterSelect = 0;
            else if (readsAfterSelect >= 0 && request.Body is { } body && body.Contains("GetSurroundModeStatus", StringComparison.Ordinal)
                && ++readsAfterSelect == 3)
                receiver.SoundMode = "ROCK ARENA";
            return Task.FromResult<HttpResponseMessage?>(null);
        };

        await plugin.SendDeviceCommandAsync("main",
            TestHost.Command(DeviceCommandValue.OpenEnum("mediaplayer.soundMode", "ROCK ARENA")), default);

        readsAfterSelect.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task A_sound_mode_that_cannot_be_read_back_says_that_it_may_have_been_set()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        var selected = false;
        receiver.Intercept = (request, _) =>
        {
            if (request.PathAndQuery.EndsWith("MSMATRIX", StringComparison.Ordinal)) selected = true;
            else if (selected && request.Body is not null) throw new HttpRequestException("broken");
            return Task.FromResult<HttpResponseMessage?>(null);
        };

        var act = () => plugin.SendDeviceCommandAsync("main",
            TestHost.Command(DeviceCommandValue.OpenEnum("mediaplayer.soundMode", "MATRIX")), default);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*'MATRIX'*may have been*");
    }

    private static bool IsSoundModeRead(ReceivedRequest request) => ScriptedReceiver.IsSoundModeRead(request);

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 10)]
    public async Task The_sound_mode_is_read_back_every_half_second_until_the_window_ends(bool powerOn, int seconds)
    {
        var clock = new ManualTimeProvider();
        var receiver = new ScriptedReceiver { On = !powerOn };
        receiver.IgnoredSoundModes.Add("ROCK ARENA");
        var (plugin, _) = await TestHost.StartTimedAsync(receiver, clock);
        await using var _1 = plugin;
        receiver.ForgetRequests();
        var values = new List<DeviceCommandValue> { DeviceCommandValue.OpenEnum("mediaplayer.soundMode", "ROCK ARENA") };
        if (powerOn) values.Add(DeviceCommandValue.Toggle("mediaplayer.isOn", true));

        var send = plugin.SendDeviceCommandAsync("main", new DeviceCommand(DeviceType.MediaPlayer, values), default);
        var started = clock.GetUtcNow();
        var step = TimeSpan.FromMilliseconds(500);
        for (var waited = step; waited <= TimeSpan.FromSeconds(seconds); waited += step)
        {
            await clock.WhenArmedAtAsync(started + waited);
            send.IsCompleted.Should().BeFalse();
            clock.Advance(step);
        }

        var act = () => send;
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*did not switch*ROCK ARENA*within {seconds} seconds*may still switch*");
        receiver.Requests.Count(IsSoundModeRead).Should().Be(seconds * 2 + (powerOn ? 3 : 2));
    }

    [Fact]
    public async Task A_stop_during_the_read_back_says_that_the_sound_mode_may_have_been_set()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        var reads = 0;
        receiver.Intercept = async (request, _) =>
        {
            if (!IsSoundModeRead(request) || ++reads < 2) return null;
            await plugin.StopAsync(CancellationToken.None);
            throw new ObjectDisposedException(nameof(HttpClient));
        };

        var act = () => plugin.SendDeviceCommandAsync("main",
            TestHost.Command(DeviceCommandValue.OpenEnum("mediaplayer.soundMode", "MATRIX")), default);

        (await act.Should().ThrowAsync<TimeoutException>()).Which.Message
            .Should().Contain("sent but not confirmed").And.NotContain("disposed");
    }

    private static async Task SendWithReportsAsync(
        ScriptedReceiver receiver, string trigger, string reportAfterTrigger, params DeviceCommandValue[] values)
    {
        receiver.Intercept = (request, _) =>
        {
            if (request.PathAndQuery.EndsWith(trigger, StringComparison.Ordinal)) receiver.ReportOnNextRead(reportAfterTrigger);
            return Task.FromResult<HttpResponseMessage?>(null);
        };
        await SentAsync(receiver, "main", values);
    }

    private static DeviceCommandValue SoundMode(string mode) => DeviceCommandValue.OpenEnum("mediaplayer.soundMode", mode);

    public static TheoryData<string, string, bool> ChangesWithAnotherCause => new()
    {
        { "SUPER STADIUM", "Dolby Surround", false },
        { "PURE DIRECT", "Dolby Digital +", false },
        { "ROCK ARENA", "Rock Arena", true },
        { "DOLBY DIGITAL", "Dolby Surround", true },
        { "DTS SURROUND", "DTS NEO:6 M", true },
    };

    [Theory]
    [MemberData(nameof(ChangesWithAnotherCause))]
    public async Task With_a_new_source_only_a_report_that_names_the_sound_mode_confirms_it(string mode, string after, bool confirmed)
    {
        var receiver = new ScriptedReceiver();
        receiver.IgnoredSoundModes.Add(mode);

        var act = () => SendWithReportsAsync(receiver, "SICD", after,
            DeviceCommandValue.OpenEnum("mediaplayer.source", "CD"), SoundMode(mode));

        await ExpectAsync(act, mode, confirmed);
    }

    [Theory]
    [MemberData(nameof(ChangesWithAnotherCause))]
    public async Task With_a_power_on_only_a_report_that_names_the_sound_mode_confirms_it(string mode, string after, bool confirmed)
    {
        var receiver = new ScriptedReceiver { On = false };
        receiver.IgnoredSoundModes.Add(mode);

        var act = () => SendWithReportsAsync(receiver, "1+PowerOn", after,
            DeviceCommandValue.Toggle("mediaplayer.isOn", true), SoundMode(mode));

        await ExpectAsync(act, mode, confirmed);
    }

    [Fact]
    public async Task Leaving_all_zone_stereo_does_not_confirm_a_sound_mode_the_receiver_ignores()
    {
        var receiver = new ScriptedReceiver { SoundMode = "All Zone Stereo" };
        receiver.IgnoredSoundModes.Add("MATRIX");

        var act = () => SendWithReportsAsync(receiver, "MNZST OFF", "Stereo", SoundMode("MATRIX"));

        await ExpectAsync(act, "MATRIX", confirmed: false);
    }

    private static async Task ExpectAsync(Func<Task> act, string mode, bool confirmed)
    {
        if (confirmed) await act.Should().NotThrowAsync();
        else await act.Should().ThrowAsync<TimeoutException>().WithMessage($"*'{mode}' was sent but not confirmed*");
    }

    [Theory]
    [InlineData("MATRIX", true)]
    [InlineData("Stereo", false)]
    public async Task A_sound_mode_that_cannot_be_read_before_it_is_sent_does_not_hold_back_the_rest(string reportedAfter, bool confirmed)
    {
        var receiver = new ScriptedReceiver();
        receiver.IgnoredSoundModes.Add("MATRIX");
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        receiver.ForgetRequests();
        var reads = 0;
        receiver.Intercept = (request, _) =>
        {
            if (!IsSoundModeRead(request)) return Task.FromResult<HttpResponseMessage?>(null);
            if (++reads == 1) throw new HttpRequestException("broken");
            receiver.SoundMode = reportedAfter;
            return Task.FromResult<HttpResponseMessage?>(null);
        };

        var act = () => plugin.SendDeviceCommandAsync("main", new DeviceCommand(DeviceType.MediaPlayer,
            [SoundMode("MATRIX"), DeviceCommandValue.Number("mediaplayer.volume", 45), DeviceCommandValue.Toggle("mediaplayer.isMuted", true)]), default);

        if (confirmed) await act.Should().NotThrowAsync();
        else (await act.Should().ThrowAsync<TimeoutException>()).Which.Message.Should()
            .Contain("'MATRIX' was sent but not confirmed").And.Contain("other values of the command were sent");
        receiver.Requests.Where(r => r.PathAndQuery.Contains("formiPhoneApp", StringComparison.Ordinal)).Select(r => r.PathAndQuery)
            .Should().Equal("/goform/formiPhoneAppVolume.xml?1+-35.0", "/goform/formiPhoneAppMute.xml?1+MuteOn", "/goform/formiPhoneAppDirect.xml?MSMATRIX");
    }

    [Theory]
    [InlineData("ROCK ARENA", true)]
    [InlineData("STEREO", false)]
    public async Task An_older_receiver_is_read_back_through_its_status_documents(string reportedAfter, bool switched)
    {
        var receiver = new RecordedReceiver("AVR-3312", 80);
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        receiver.ForgetRequests();
        var selected = false;
        receiver.Intercept = (request, _) =>
        {
            selected |= request.PathAndQuery.EndsWith("MSROCK ARENA", StringComparison.Ordinal);
            var file = Path.GetFileName(request.PathAndQuery.Split('?')[0]);
            if (!selected || !file.StartsWith("formMainZone_", StringComparison.Ordinal))
                return Task.FromResult<HttpResponseMessage?>(null);
            var recorded = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Recorded", "AVR-3312-" + file))
                .Replace("STEREO", reportedAfter, StringComparison.Ordinal);
            return Task.FromResult<HttpResponseMessage?>(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(recorded) });
        };

        var act = () => plugin.SendDeviceCommandAsync("main",
            TestHost.Command(DeviceCommandValue.OpenEnum("mediaplayer.soundMode", "ROCK ARENA")), default);

        if (switched) await act.Should().NotThrowAsync();
        else await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*still reports 'STEREO'*");
        receiver.Requests.Should().Contain(r => r.PathAndQuery.Contains("formMainZone_MainZoneXmlStatus"))
            .And.NotContain(r => r.Body != null && r.Body.Contains("GetSurroundModeStatus"));
    }

    [Fact]
    public async Task A_command_with_a_value_the_receiver_cannot_take_sends_nothing()
    {
        var receiver = new ScriptedReceiver();
        var act = () => SentAsync(receiver, "main",
            DeviceCommandValue.Number("mediaplayer.volume", 20), DeviceCommandValue.OpenEnum("mediaplayer.source", "Turntable"));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Turntable*Projector*");
        receiver.Requests.Should().NotContain(r => r.PathAndQuery.Contains("formiPhoneApp"));
    }

    [Fact]
    public async Task Transport_commands_need_a_network_audio_source()
    {
        var act = () => SentAsync(new ScriptedReceiver(), "main",
            DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*network audio source*");

        (await SentAsync(new ScriptedReceiver { Source = "NET" }, "main",
                DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Pause)))
            .Should().Equal("/goform/formiPhoneAppDirect.xml?NS9B");
    }

    [Fact]
    public async Task A_2016_receiver_has_no_track_skipping_on_its_local_interface()
    {
        var act = () => SentAsync(new ScriptedReceiver { Source = "NET" }, "main",
            DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Next));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no 'next' command*");
    }

    [Fact]
    public async Task Track_skipping_is_posted_to_the_network_audio_page_of_an_older_receiver()
    {
        var receiver = new RecordedReceiver("AVR-3312", 80);
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;

        await plugin.SendDeviceCommandAsync("main",
            TestHost.Command(DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Next)), default);

        receiver.Requests.Should().ContainSingle(r => r.PathAndQuery == "/NetAudio/index.put.asp")
            .Which.Body.Should().Contain("cmd0=PutNetAudioCommand%2FCurDown");
    }

    [Fact]
    public async Task A_command_is_followed_by_a_new_reading_of_the_receiver()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;

        for (var volume = 10; volume < 10 + TestHost.MoreThanTheReadingsOfAStart; volume++)
        {
            var read = receiver.NextReadingAsync();
            await plugin.SendDeviceCommandAsync("main",
                TestHost.Command(DeviceCommandValue.Number("mediaplayer.volume", volume)), default);
            await read;
        }
    }

    [Fact]
    public async Task A_volume_between_two_steps_goes_to_the_nearest_half_decibel()
    {
        (await SentAsync(new ScriptedReceiver(), "main", DeviceCommandValue.Number("mediaplayer.volume", 45.3)))
            .Should().Equal("/goform/formiPhoneAppVolume.xml?1+-34.5");
    }

    [Fact]
    public async Task A_command_the_receiver_does_not_answer_in_time_says_that_it_may_have_run()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        receiver.Intercept = (request, _) => request.PathAndQuery.Contains("formiPhoneApp")
            ? throw new TaskCanceledException("timed out")
            : Task.FromResult<HttpResponseMessage?>(null);

        var act = () => plugin.SendDeviceCommandAsync("main",
            TestHost.Command(DeviceCommandValue.Toggle("mediaplayer.isOn", true)), default);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*may have been executed*");
    }

    [Theory]
    [InlineData(HttpRequestError.ResponseEnded)]
    [InlineData(HttpRequestError.Unknown)]
    public async Task A_connection_that_breaks_before_the_answer_says_that_the_command_may_have_run(HttpRequestError error)
    {
        var act = () => WithAnswerToCommands(() => throw new HttpRequestException(error, "broken"));

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*may have been executed*");
    }

    [Fact]
    public async Task A_refused_command_names_the_refusal()
    {
        var refused = () => WithAnswerToCommands(() => new HttpResponseMessage(HttpStatusCode.Forbidden));
        await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage("*refused*403*Nothing was executed*");

        var unreachable = () => WithAnswerToCommands(
            () => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        await unreachable.Should().ThrowAsync<InvalidOperationException>().WithMessage("*could not be reached*Nothing was executed*");

        var errorPage = () => WithAnswerToCommands(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><head><title>Document Error: Data follows</title></head></html>"),
        });
        await errorPage.Should().ThrowAsync<InvalidOperationException>().WithMessage("*refused*error page*");
    }

    private static async Task WithAnswerToCommands(Func<HttpResponseMessage> answer)
    {
        var receiver = new ScriptedReceiver();
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        receiver.Intercept = (request, _) => Task.FromResult(
            request.PathAndQuery.Contains("formiPhoneApp", StringComparison.Ordinal) ? answer() : null);
        await plugin.SendDeviceCommandAsync("main",
            TestHost.Command(DeviceCommandValue.Toggle("mediaplayer.isOn", true)), default);
    }

    [Fact]
    public async Task A_command_for_a_zone_the_receiver_does_not_have_names_the_zone()
    {
        var act = () => SentAsync(new ScriptedReceiver { HasZone2 = false }, "zone2",
            DeviceCommandValue.Toggle("mediaplayer.isOn", true));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no zone 2*");
    }

    [Fact]
    public async Task A_source_chosen_in_another_zone_leaves_the_main_zone_paused()
    {
        var receiver = new RecordedReceiver("AVR-3312", 80);
        var (plugin, host) = await TestHost.StartAsync(receiver, ("Zone2", "true"));
        await using var _ = plugin;
        await plugin.SendDeviceCommandAsync("main",
            TestHost.Command(DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Pause)), default);

        receiver.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.PathAndQuery.EndsWith("formZone2_Zone2XmlStatus.xml", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "<item><Power><value>ON</value></Power><InputFuncSelect><value>GAME2</value></InputFuncSelect></item>"),
                }
                : null);
        await plugin.SendDeviceCommandAsync("zone2",
            TestHost.Command(DeviceCommandValue.OpenEnum("mediaplayer.source", "GAME2")), default);
        await plugin.TriggerResyncAsync(default);

        host.Latest("main").State.Should().Be(MediaPlayerStateTokens.Paused);
    }

    [Fact]
    public async Task A_pause_shows_as_paused_until_playback_is_resumed()
    {
        var receiver = new RecordedReceiver("AVR-3312", 80);
        var (plugin, host) = await TestHost.StartAsync(receiver);
        await using var _ = plugin;

        await plugin.SendDeviceCommandAsync("main",
            TestHost.Command(DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Pause)), default);
        await plugin.TriggerResyncAsync(default);
        host.Latest("main").State.Should().Be(MediaPlayerStateTokens.Paused);

        await plugin.SendDeviceCommandAsync("main",
            TestHost.Command(DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play)), default);
        await plugin.TriggerResyncAsync(default);
        host.Latest("main").State.Should().Be(MediaPlayerStateTokens.Playing);
    }

    [Fact]
    public async Task A_source_id_that_is_no_zone_is_refused()
    {
        var (plugin, _) = await TestHost.StartAsync(new ScriptedReceiver());
        await using var _1 = plugin;

        var act = () => plugin.SendDeviceCommandAsync("zone9",
            TestHost.Command(DeviceCommandValue.Toggle("mediaplayer.isOn", true)), default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*zone9*");
    }
}
