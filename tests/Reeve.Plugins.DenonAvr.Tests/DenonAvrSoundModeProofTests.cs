using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.DLNA.Tests;
using Xunit;

namespace Reeve.Plugins.DenonAvr.Tests;

public sealed class DenonAvrSoundModeProofTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);
    private static readonly DeviceCommandValue On = DeviceCommandValue.Toggle("mediaplayer.isOn", true);

    private static DeviceCommandValue Source(string name) => DeviceCommandValue.OpenEnum("mediaplayer.source", name);

    private static DeviceCommandValue Mode(string mode) => DeviceCommandValue.OpenEnum("mediaplayer.soundMode", mode);

    private static DeviceCommand Command(params DeviceCommandValue[] values) => new(DeviceType.MediaPlayer, values);

    private static Task<(TimeSpan Took, Exception? Failure)> SendAsync(
        ScriptedReceiver receiver, DeviceCommandValue[] values, params (double Second, Action Change)[] changes) =>
        SendAfterAsync(receiver, _ => Task.CompletedTask, values, changes);

    private static async Task<(TimeSpan Took, Exception? Failure)> SendAfterAsync(
        ScriptedReceiver receiver, Func<DenonAvrPlugin, Task> prepare, DeviceCommandValue[] values,
        params (double Second, Action Change)[] changes)
    {
        var clock = new ManualTimeProvider();
        var (plugin, _) = await TestHost.StartTimedAsync(receiver, clock);
        await using var _1 = plugin;
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromHours(1));
        await prepare(plugin);
        var started = clock.GetUtcNow();
        var send = plugin.SendDeviceCommandAsync("main", Command(values), default);
        while (await Task.WhenAny(send, clock.WhenArmedAtAsync(clock.GetUtcNow() + Step)) != send)
        {
            var next = clock.GetUtcNow() + Step - started;
            foreach (var (second, change) in changes)
                if (next.TotalSeconds >= second && (next - Step).TotalSeconds < second) change();
            clock.Advance(Step);
        }

        var took = clock.GetUtcNow() - started;
        try { await send; return (took, null); }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { return (took, ex); }
    }

    private static ScriptedReceiver Slow(string soundMode) =>
        new() { SoundMode = soundMode, Ignores = path => !path.Contains("Volume", StringComparison.Ordinal) };

    [Theory]
    [InlineData("STEREO", "Stereo", "Dolby Audio - DD+", 0.5)]
    [InlineData("STEREO", "Stereo", "Dolby Audio - DD+", 1)]
    [InlineData("STEREO", "Stereo", "Dolby Audio - DD+", 2.5)]
    [InlineData("DOLBY DIGITAL", "Dolby Atmos", "Stereo", 1)]
    public async Task A_report_from_before_the_new_source_does_not_confirm_the_sound_mode(
        string mode, string before, string ofTheNewSource, double second)
    {
        var receiver = Slow(before);

        var (_, failure) = await SendAsync(receiver, [Source("CD"), Mode(mode)],
            (second, () => (receiver.Source, receiver.SoundMode) = ("CD", ofTheNewSource)));

        failure.Should().BeOfType<TimeoutException>().Which.Message.Should().Contain($"'{mode}' was sent but not confirmed");
    }

    [Fact]
    public async Task A_sound_mode_that_the_new_source_replaces_a_moment_later_is_not_confirmed()
    {
        var receiver = Slow("Dolby Audio - DD+");

        var (_, failure) = await SendAsync(receiver, [Source("CD"), Mode("STEREO")],
            (0.5, () => (receiver.Source, receiver.SoundMode) = ("CD", "Stereo")),
            (1, () => receiver.SoundMode = "Dolby Surround"));

        failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_receiver_that_does_not_react_after_a_power_on_confirms_nothing()
    {
        var receiver = Slow("Stereo");
        receiver.On = false;

        var (took, failure) = await SendAsync(receiver, [On, Source("CD"), Mode("STEREO")], (2, () => receiver.On = true));

        failure.Should().BeOfType<TimeoutException>();
        took.Should().Be(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_sound_mode_that_stands_for_a_second_with_the_new_source_is_confirmed()
    {
        var receiver = Slow("Dolby Surround");

        var (took, failure) = await SendAsync(receiver, [Source("CD"), Mode("STEREO")],
            (0.5, () => receiver.Source = "CD"), (1, () => receiver.SoundMode = "Stereo"));

        failure.Should().BeNull();
        took.Should().Be(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task A_sound_mode_that_arrives_at_the_end_of_the_wait_still_has_to_stand_for_a_second()
    {
        var receiver = Slow("Dolby Surround");

        var (took, failure) = await SendAsync(receiver, [Source("CD"), Mode("STEREO")],
            (0.5, () => receiver.Source = "CD"), (3, () => receiver.SoundMode = "Stereo"));

        failure.Should().BeNull();
        took.Should().Be(TimeSpan.FromSeconds(4));
    }

    public static TheoryData<bool> ValuesTheZoneAlreadyHas => [true, false];

    [Theory]
    [MemberData(nameof(ValuesTheZoneAlreadyHas))]
    public async Task A_power_or_source_value_the_zone_already_has_leaves_any_change_as_proof(bool power)
    {
        var receiver = Slow("Dolby Surround");

        var (took, failure) = await SendAsync(receiver, [power ? On : Source("Projector"), Mode("AURO3D")],
            (0.5, () => receiver.SoundMode = "Auro-2D Surround"));

        failure.Should().BeNull();
        took.Should().Be(Step);
    }

    private static Func<DenonAvrPlugin, Task> Unseen(Action change) => _ =>
    {
        change();
        return Task.CompletedTask;
    };

    private static Func<DenonAvrPlugin, Task> SentAMomentAgo(ScriptedReceiver receiver, DeviceCommandValue value) => async plugin =>
    {
        var arrived = receiver.NextRequestAsync(r => r.PathAndQuery.StartsWith("/goform/formiPhoneApp", StringComparison.Ordinal));
        _ = plugin.SendDeviceCommandAsync("main", Command(value), default);
        await arrived;
    };

    [Fact]
    public async Task A_source_that_changed_unseen_makes_the_requested_one_new()
    {
        var receiver = Slow("Dolby Audio - DD+");

        var (_, failure) = await SendAfterAsync(receiver, Unseen(() => (receiver.Source, receiver.SoundMode) = ("CD", "Stereo")),
            [Source("Projector"), Mode("MATRIX")],
            (0.5, () => (receiver.Source, receiver.SoundMode) = ("BD", "Dolby Audio - DD+")));

        failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_receiver_that_was_switched_off_unseen_makes_the_power_new()
    {
        var receiver = Slow("Stereo");

        var (_, failure) = await SendAfterAsync(receiver, Unseen(() => receiver.On = false), [On, Mode("MATRIX")],
            (0.5, () => (receiver.On, receiver.SoundMode) = (true, "Dolby Audio - DD+")));

        failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_receiver_that_was_switched_off_unseen_gets_the_time_a_power_on_takes()
    {
        var receiver = Slow("Dolby Surround");

        var (took, failure) = await SendAfterAsync(receiver, Unseen(() => receiver.On = false), [On, Mode("STEREO")],
            (5, () => (receiver.On, receiver.SoundMode) = (true, "Stereo")));

        failure.Should().BeNull();
        took.Should().Be(TimeSpan.FromSeconds(6));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_source_sent_a_moment_ago_and_not_shown_yet_makes_the_requested_one_new(bool shownInBetween)
    {
        var receiver = Slow("Dolby Audio - DD+");

        var (_, failure) = await SendAfterAsync(receiver, SentAMomentAgo(receiver, Source("CD")),
            [Source("Projector"), Mode("MATRIX")],
            (0.5, () => (receiver.Source, receiver.SoundMode) = (shownInBetween ? "CD" : "BD", "Stereo")),
            (1, () => (receiver.Source, receiver.SoundMode) = ("BD", "Dolby Surround")));

        failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_sound_mode_alone_waits_for_the_source_sent_a_moment_ago()
    {
        var receiver = Slow("Stereo");

        var (_, failure) = await SendAfterAsync(receiver, SentAMomentAgo(receiver, Source("CD")),
            [Mode("STEREO")],
            (2, () => (receiver.Source, receiver.SoundMode) = ("CD", "Dolby Audio - DD+")));

        failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_sound_mode_that_waited_in_vain_for_a_source_names_the_source()
    {
        var receiver = Slow("Stereo");

        var (_, failure) = await SendAfterAsync(receiver, SentAMomentAgo(receiver, Source("CD")), [Mode("MATRIX")],
            (0.5, () => receiver.SoundMode = "Matrix"));

        failure.Should().BeOfType<TimeoutException>().Which.Message.Should()
            .Contain("source 'Projector' instead of 'CD'").And.Contain("'MATRIX' was sent but not confirmed");
    }

    private static Func<DenonAvrPlugin, Task> SwitchedOffAndOnByRemote(ScriptedReceiver receiver) => async plugin =>
    {
        await plugin.SendDeviceCommandAsync("main", Command(DeviceCommandValue.Toggle("mediaplayer.isOn", false)), default);
        receiver.On = true;
    };

    [Fact]
    public async Task A_sound_mode_is_confirmed_after_somebody_switched_the_receiver_on_again()
    {
        var receiver = new ScriptedReceiver { SoundMode = "Dolby Surround" };

        var (_, failure) = await SendAfterAsync(receiver, SwitchedOffAndOnByRemote(receiver), [Mode("STEREO")]);

        failure.Should().BeNull();
    }

    [Fact]
    public async Task A_receiver_that_is_on_again_is_not_said_to_be_in_standby()
    {
        var receiver = new ScriptedReceiver { SoundMode = "Dolby Surround" };
        receiver.IgnoredSoundModes.Add("MATRIX");

        var (_, failure) = await SendAfterAsync(receiver, SwitchedOffAndOnByRemote(receiver), [Mode("MATRIX")]);

        failure!.Message.Should().NotContain("standby").And.Contain("still reports");
    }

    [Fact]
    public async Task A_sound_mode_for_a_receiver_that_goes_off_meanwhile_names_standby()
    {
        var receiver = Slow("Dolby Surround");

        var (_, failure) = await SendAsync(receiver, [Mode("MATRIX")], (0.5, () => receiver.On = false));

        failure!.Message.Should().Contain("main zone is in standby");
    }

    [Fact]
    public async Task A_command_right_after_a_power_on_is_sent_although_the_receiver_still_shows_standby()
    {
        var receiver = new ScriptedReceiver { On = false, Ignores = path => path.Contains("Power.xml", StringComparison.Ordinal) };

        var (_, failure) = await SendAfterAsync(receiver, SentAMomentAgo(receiver, On), [DeviceCommandValue.Number("mediaplayer.volume", 60)]);

        failure.Should().BeNull();
        receiver.Volume.Should().Be("-20.0");
    }

    [Fact]
    public async Task A_source_that_changes_meanwhile_does_not_confirm_the_sound_mode()
    {
        var receiver = Slow("Stereo");

        var (_, failure) = await SendAsync(receiver, [Mode("MATRIX")],
            (0.5, () => (receiver.Source, receiver.SoundMode) = ("CD", "Dolby Audio - DD+")));

        failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task A_reading_that_fails_before_the_first_step_is_not_tried_again_before_the_sound_mode()
    {
        var receiver = new ScriptedReceiver();
        var reads = 0;
        var readsBeforeTheMode = 0;
        receiver.Intercept = (request, _) =>
        {
            if (request.PathAndQuery.Contains("?MS", StringComparison.Ordinal)) readsBeforeTheMode = reads;
            return ScriptedReceiver.IsSoundModeRead(request) && ++reads == 1
                ? throw new HttpRequestException("The connection was closed.")
                : Task.FromResult<HttpResponseMessage?>(null);
        };

        var (_, failure) = await SendAsync(receiver, [Source("CD"), Mode("MATRIX")]);

        failure.Should().BeNull();
        readsBeforeTheMode.Should().Be(1);
    }

    [Fact]
    public async Task The_other_values_do_not_wait_for_the_sound_mode_to_be_read()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Intercept = async (request, ct) =>
        {
            if (ScriptedReceiver.IsSoundModeRead(request)) await hanging.Task.WaitAsync(ct);
            return null;
        };
        var muted = receiver.NextRequestAsync(r => r.PathAndQuery.Contains("Mute.xml", StringComparison.Ordinal));

        var send = plugin.SendDeviceCommandAsync("main", Command(
            Mode("MATRIX"), DeviceCommandValue.Number("mediaplayer.volume", 45), DeviceCommandValue.Toggle("mediaplayer.isMuted", true)), default);

        await muted;
        hanging.SetResult();
        await send;
    }
}
