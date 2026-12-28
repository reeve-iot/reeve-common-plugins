using System.Net;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.DLNA.Tests;
using Xunit;

namespace Reeve.Plugins.DenonAvr.Tests;

public sealed class DenonAvrUnsteadyReceiverTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);
    private static readonly DeviceCommandValue On = DeviceCommandValue.Toggle("mediaplayer.isOn", true);
    private static readonly DeviceCommandValue Off = DeviceCommandValue.Toggle("mediaplayer.isOn", false);

    private static DeviceCommandValue Volume(double percent) => DeviceCommandValue.Number("mediaplayer.volume", percent);

    private static DeviceCommandValue Mute(bool muted) => DeviceCommandValue.Toggle("mediaplayer.isMuted", muted);

    private static DeviceCommandValue Mode(string mode) => DeviceCommandValue.OpenEnum("mediaplayer.soundMode", mode);

    private static bool IsCommand(ReceivedRequest request) => request.PathAndQuery.StartsWith("/goform/formiPhoneApp", StringComparison.Ordinal);

    private static async Task<(Exception?[] Failures, TimeSpan Took)> PlayAsync(
        ScriptedReceiver receiver, (double Second, DeviceCommandValue Value)[] commands, params (double Second, Action Change)[] changes)
    {
        var clock = new ManualTimeProvider();
        var (plugin, _) = await TestHost.StartTimedAsync(receiver, clock);
        await using var _1 = plugin;
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromHours(1));
        var started = clock.GetUtcNow();
        var sent = new List<Task>();
        while (true)
        {
            var now = (clock.GetUtcNow() - started).TotalSeconds;
            foreach (var (second, change) in changes)
                if (second == now) change();
            foreach (var (second, value) in commands)
            {
                if (second != now) continue;
                var arrived = receiver.NextRequestAsync(IsCommand);
                var command = plugin.SendDeviceCommandAsync("main", TestHost.Command(value), default);
                sent.Add(command);
                await Task.WhenAny(command, arrived);
            }

            var finished = Task.WhenAll(sent);
            var armed = clock.WhenArmedAtAsync(clock.GetUtcNow() + Step);
            if (await Task.WhenAny(finished, armed) == finished && sent.Count == commands.Length) break;
            clock.Advance(Step);
        }

        return (sent.Select(task => task.Exception?.InnerException).ToArray(), clock.GetUtcNow() - started);
    }

    private static async Task<Exception?> SendAsync(ScriptedReceiver receiver, DeviceCommandValue value, params (double Second, Action Change)[] changes) =>
        (await PlayAsync(receiver, [(0, value)], changes)).Failures.Single();

    private static void Answer(ScriptedReceiver receiver, Func<ReceivedRequest, bool> match, Func<HttpResponseMessage?> answer) =>
        receiver.Intercept = (request, _) => Task.FromResult(match(request) ? answer() : null);

    [Fact]
    public async Task A_receiver_that_leaves_the_network_when_it_is_switched_off_is_off()
    {
        var receiver = new ScriptedReceiver();
        Answer(receiver, _ => !receiver.On, () => throw new HttpRequestException("Connection refused"));

        (await SendAsync(receiver, Off)).Should().BeNull();
    }

    [Fact]
    public async Task A_receiver_that_does_not_answer_in_time_after_it_was_switched_off_is_off()
    {
        var receiver = new ScriptedReceiver();
        Answer(receiver, _ => !receiver.On, () => throw new TaskCanceledException("The request timed out."));

        (await SendAsync(receiver, Off)).Should().BeNull();
    }

    [Fact]
    public async Task A_receiver_that_answers_with_errors_after_it_was_switched_off_is_not_taken_for_off()
    {
        var receiver = new ScriptedReceiver();
        Answer(receiver, r => !receiver.On && ScriptedReceiver.IsReadBack(r), () => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        (await SendAsync(receiver, Off)).Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_receiver_that_is_still_starting_and_does_not_answer_is_not_taken_for_off()
    {
        var receiver = new ScriptedReceiver { On = false, Ignores = _ => true };
        Answer(receiver, r => ScriptedReceiver.IsReadBack(r), () => throw new HttpRequestException("Connection refused"));

        var (failures, _) = await PlayAsync(receiver, [(0, On), (0.5, Off)]);

        failures[1].Should().BeOfType<TimeoutException>();
    }

    public enum Failure { CutOff, ServerError, NoXml }

    private static HttpResponseMessage Fail(Failure failure) => failure switch
    {
        Failure.CutOff => throw new HttpRequestException("The connection was closed."),
        Failure.ServerError => new HttpResponseMessage(HttpStatusCode.InternalServerError),
        _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("busy") },
    };

    [Theory]
    [InlineData(Failure.CutOff)]
    [InlineData(Failure.ServerError)]
    [InlineData(Failure.NoXml)]
    public async Task One_reading_that_fails_does_not_decide_about_a_volume(Failure failure)
    {
        var receiver = new ScriptedReceiver();
        var reads = 0;
        Answer(receiver, r => ScriptedReceiver.IsReadBack(r) && ++reads == 1, () => Fail(failure));

        (await SendAsync(receiver, Volume(60))).Should().BeNull();
    }

    [Theory]
    [InlineData(Failure.CutOff)]
    [InlineData(Failure.ServerError)]
    [InlineData(Failure.NoXml)]
    public async Task One_reading_that_fails_does_not_decide_about_a_sound_mode(Failure failure)
    {
        var receiver = new ScriptedReceiver { SoundMode = "Dolby Surround" };
        var reads = 0;
        Answer(receiver, r => ScriptedReceiver.IsSoundModeRead(r) && ++reads == 2, () => Fail(failure));

        (await SendAsync(receiver, Mode("STEREO"))).Should().BeNull();
    }

    [Fact]
    public async Task A_receiver_whose_web_server_starts_late_is_on()
    {
        var receiver = new ScriptedReceiver { On = false };
        var away = true;
        Answer(receiver, r => away && ScriptedReceiver.IsReadBack(r), () => throw new HttpRequestException("Connection refused"));

        (await SendAsync(receiver, On, (2, () => away = false))).Should().BeNull();
    }

    [Fact]
    public async Task After_a_reading_that_hung_no_other_is_started()
    {
        var receiver = new ScriptedReceiver();
        Answer(receiver, ScriptedReceiver.IsReadBack, () => throw new TaskCanceledException("The request timed out."));

        (await SendAsync(receiver, Volume(60))).Should().BeOfType<TimeoutException>();

        receiver.ReadBacks.Should().Be(1);
    }

    private static bool AsksWho(ReceivedRequest request) => request.PathAndQuery == "/goform/Deviceinfo.xml";

    [Fact]
    public async Task A_volume_sent_while_the_power_on_still_waits_is_not_refused()
    {
        var receiver = new ScriptedReceiver { On = false };
        var (plugin, _) = await TestHost.StartAsync(receiver, TimeSpan.FromSeconds(3));
        await using var _1 = plugin;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        receiver.Intercept = async (request, ct) =>
        {
            if (AsksWho(request) && Interlocked.Increment(ref asked) == 1) await held.Task.WaitAsync(ct);
            return null;
        };
        var waiting = receiver.NextRequestAsync(AsksWho);
        var on = plugin.SendDeviceCommandAsync("main", TestHost.Command(On), default);
        await waiting;

        await plugin.SendDeviceCommandAsync("main", TestHost.Command(Volume(60)), default);
        held.SetResult();
        await on;

        receiver.Volume.Should().Be("-20.0");
    }

    [Fact]
    public async Task A_power_on_that_could_not_be_sent_does_not_count()
    {
        var receiver = new ScriptedReceiver { On = false };
        Answer(receiver, r => r.PathAndQuery.Contains("Power.xml", StringComparison.Ordinal),
            () => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"));

        var (failures, _) = await PlayAsync(receiver, [(0, On), (0, Volume(60))]);

        failures[1].Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("standby").And.Contain("not sent");
    }

    public static TheoryData<string, double> SentBeforeWith()
    {
        var cases = new TheoryData<string, double>();
        foreach (var value in new[] { "power", "volume", "mute" })
            foreach (var second in new[] { 0, 0.5, 1 })
                cases.Add(value, second);
        return cases;
    }

    private static (DeviceCommandValue First, DeviceCommandValue Second, Action<ScriptedReceiver> ShowFirst, Action<ScriptedReceiver> ShowSecond) Pair(string value) =>
        value switch
        {
            "power" => (On, Off, r => r.On = true, r => r.On = false),
            "volume" => (Volume(60), Volume(45), r => r.Volume = "-20.0", r => r.Volume = "-35.0"),
            _ => (Mute(true), Mute(false), r => r.Muted = "on", r => r.Muted = "off"),
        };

    [Theory]
    [MemberData(nameof(SentBeforeWith))]
    public async Task A_report_from_before_the_previous_command_does_not_confirm_the_next_one(string value, double second)
    {
        var (first, next, showFirst, _) = Pair(value);
        var receiver = new ScriptedReceiver { On = value != "power", Ignores = _ => true };

        var (failures, _) = await PlayAsync(receiver, [(0, first), (second, next)], (1.5, () => showFirst(receiver)));

        failures[1].Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(SentBeforeWith))]
    public async Task A_value_that_comes_back_after_the_previous_one_was_seen_is_confirmed(string value, double second)
    {
        var (first, next, showFirst, showSecond) = Pair(value);
        var receiver = new ScriptedReceiver { On = value != "power", Ignores = _ => true };

        var (failures, _) = await PlayAsync(
            receiver, [(0, first), (second, next)], (second + 0.5, () => showFirst(receiver)), (second + 1.5, () => showSecond(receiver)));

        failures[1].Should().BeNull();
    }

    [Theory]
    [InlineData("volume")]
    [InlineData("mute")]
    public async Task A_value_that_goes_back_after_the_previous_command_was_confirmed_is_confirmed_at_once(string value)
    {
        var (first, next, _, _) = Pair(value);

        var (failures, took) = await PlayAsync(new ScriptedReceiver(), [(0, first), (0.5, next)]);

        failures.Should().OnlyContain(failure => failure == null);
        took.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("power")]
    [InlineData("volume")]
    [InlineData("mute")]
    public async Task A_value_has_to_stand_when_the_previous_one_was_never_seen(string value)
    {
        var (first, next, _, _) = Pair(value);
        var receiver = new ScriptedReceiver { On = value != "power", Ignores = _ => true };

        var (failures, took) = await PlayAsync(receiver, [(0, first), (0, next)]);

        failures[1].Should().BeNull();
        took.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task A_reading_that_began_before_the_end_of_the_window_does_not_decide()
    {
        var clock = new ManualTimeProvider();
        var receiver = new ScriptedReceiver { Ignores = _ => true };
        var (plugin, _) = await TestHost.StartTimedAsync(receiver, clock);
        await using var _1 = plugin;
        var slow = TimeSpan.FromSeconds(4);
        receiver.Intercept = async (request, ct) =>
        {
            if (ScriptedReceiver.IsReadBack(request)) await Task.Delay(slow, clock, ct);
            return null;
        };

        var send = plugin.SendDeviceCommandAsync("main", TestHost.Command(Volume(60)), default);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + slow);
        clock.Advance(slow);
        await Task.WhenAny(send, clock.WhenArmedAtAsync(clock.GetUtcNow() + slow));
        receiver.Volume = "-20.0";
        clock.Advance(slow);

        await send.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task When_every_value_failed_no_other_values_are_mentioned()
    {
        var receiver = new ScriptedReceiver { Ignores = _ => true };
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;

        var both = () => plugin.SendDeviceCommandAsync("main", new DeviceCommand(DeviceType.MediaPlayer, [Volume(60), Mute(true)]), default);

        (await both.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().NotContain("other values");
    }

    private static DenonAvrSourceList Sources(params string[] functions) => DenonAvrSourceList.Build(
        functions.Select(f => new DenonAvrSourceFunction(f, f)).ToList(), DenonAvrSourceChanges.None, mapFunctionNames: true, showDeleted: true);

    [Fact]
    public void Sources_that_share_a_status_code_are_both_shown_by_it()
    {
        var sources = Sources("Tuner", "FM", "CD");

        sources.IsShownAs("Tuner", "TUNER").Should().BeTrue();
        sources.IsShownAs("FM", "TUNER").Should().BeTrue();
        sources.IsShownAs("CD", "TUNER").Should().BeFalse();
    }

    [Theory]
    [InlineData("IRADIO")]
    [InlineData("SPOTIFY")]
    [InlineData("Spotify")]
    [InlineData("HEOS")]
    public void The_network_source_is_shown_by_every_service_it_plays(string code)
    {
        Sources("NETWORK", "CD").IsShownAs("NETWORK", code).Should().BeTrue();
        Sources("NETWORK", "CD").IsShownAs("CD", code).Should().BeFalse();
    }
}
