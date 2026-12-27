using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.AndroidTvRemote.Protocol;
using Reeve.Plugins.AndroidTvRemote.Simulator;
using Reeve.Plugins.AndroidTvRemote.Tests.Support;
using Xunit;

namespace Reeve.Plugins.AndroidTvRemote.Tests;

public sealed class AfterWakeTests
{
    public enum OwnReport { BeforeTheKey, WhileTheKeyWaits, AfterTheKey, Never }

    private static readonly AndroidTvRemoteCommandTimes Times = new()
    {
        Power = TimeSpan.FromMinutes(400),
        Launch = TimeSpan.FromMinutes(300),
        Report = TimeSpan.FromMinutes(200),
        Volume = TimeSpan.FromMinutes(5000),
        Settling = TimeSpan.FromMinutes(50),
        OwnReport = TimeSpan.FromMinutes(20),
        Quiet = TimeSpan.FromMinutes(10),
        AfterWake = TimeSpan.FromMinutes(1000),
    };

    private static readonly TvLinkTimes Links = Tv.Links with { Silence = TimeSpan.FromHours(1000) };

    private static readonly AndroidTvRemotePauses Pauses = Tv.Patient with { Probe = TimeSpan.FromHours(1000) };

    private sealed class Night(SimulatedTv tv, ObservedHost host, ManualTimeProvider clock, AndroidTvRemotePlugin plugin) : IAsyncDisposable
    {
        private readonly TaskCompletionSource handled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private ulong pings;

        public SimulatedTv Tv => tv;

        public ObservedHost Host => host;

        public ManualTimeProvider Clock => clock;

        public static async Task<Night> FallsAsync(int level, bool muted, int levelLater, bool mutedLater)
        {
            var tv = new SimulatedTv();
            var host = new ObservedHost();
            var clock = new ManualTimeProvider();
            await tv.SetVolumeAsync(level, muted);
            var plugin = Support.Tv.Plugin(host, tv, await Support.Tv.ConfigAsync(tv), Pauses, Times, Links, clock);
            await plugin.StartAsync(CancellationToken.None);
            await host.StateAsync(s => s.AppId() is not null, "the first state");
            await tv.SwitchAsync(false);
            await host.StateAsync(s => s.IsOn is false, "the TV off");
            tv.ChangeQuietly(levelLater, mutedLater);
            var night = new Night(tv, host, clock, plugin);
            tv.BeforeKey = pressed => pressed.Code == 26 ? Task.CompletedTask : night.handled.Task;
            return night;
        }

        public Task SendAsync(DeviceCommand command) => plugin.SendDeviceCommandAsync(Support.Tv.DeviceId, command, CancellationToken.None);

        public async Task UntilEveryKeyIsHandledAsync()
        {
            await plugin.SendDeviceCommandAsync(Support.Tv.DeviceId, "sendKey", """{"key":"home"}""", CancellationToken.None);
            await tv.UntilAsync(t => t.Keys.Any(key => key.Code == 3), "the last key");
        }

        public Task SwitchOnAndAsync(DeviceCommandValue value) => plugin.SendDeviceCommandAsync(
            Support.Tv.DeviceId, Support.Tv.Command(DeviceCommandValue.Toggle(AndroidTvRemoteDeviceModel.IsOnKey, true), value), CancellationToken.None);

        public Task SwitchOnAndMuteAsync(bool muted) => SwitchOnAndAsync(DeviceCommandValue.Toggle(AndroidTvRemoteDeviceModel.IsMutedKey, muted));

        public Task SwitchOnAndSetAsync(int level) =>
            SwitchOnAndAsync(DeviceCommandValue.Number(AndroidTvRemoteDeviceModel.VolumeKey, level * 100.0 / tv.MaxLevel));

        public int VolumeKeys => tv.Keys.Count(key => key.Code != 26);

        public void HandleKeys() => handled.TrySetResult();

        public async Task TellVolumeAsync()
        {
            var published = host.Recorded.CanonicalStateChanges.Count;
            await tv.SetVolumeAsync(tv.Level, tv.IsMuted);
            await UntilPublishedAsync(published);
        }

        public async Task HandleTheKeyAsync()
        {
            var published = host.Recorded.CanonicalStateChanges.Count;
            HandleKeys();
            await UntilPublishedAsync(published);
        }

        private Task UntilPublishedAsync(int published) =>
            host.Signal.UntilAsync(() => host.Recorded.CanonicalStateChanges.Count > published, "the report of the TV");

        public async Task UntilPressedAsync()
        {
            var pressed = tv.UntilAsync(_ => VolumeKeys == 1, "the first volume key");
            var waits = clock.WhenArmedWithinAsync(Times.OwnReport, Times.OwnReport);
            if (await Task.WhenAny(pressed, waits) == waits) clock.Advance(await waits);
            await pressed;
        }

        public async Task PlayAsync(OwnReport own)
        {
            await host.StateAsync(s => s.IsOn is true, "the TV on");
            if (own is OwnReport.BeforeTheKey)
            {
                await TellVolumeAsync();
                HandleKeys();
                return;
            }

            await UntilPressedAsync();
            if (own is OwnReport.WhileTheKeyWaits) await TellVolumeAsync();
            await HandleTheKeyAsync();
            if (own is OwnReport.AfterTheKey) await TellVolumeAsync();
        }

        public async Task FinishAsync(Task command)
        {
            while (!command.IsCompleted)
            {
                var quiet = clock.WhenArmedWithinAsync(Times.Quiet, Times.Quiet);
                if (await Task.WhenAny(command, quiet) != quiet) continue;
                await UntilNothingIsOnTheWayAsync();
                clock.Advance(await quiet);
            }

            await command;
        }

        private async Task UntilNothingIsOnTheWayAsync()
        {
            for (var i = 0; i < 2; i++)
            {
                var value = ++pings;
                await tv.TellAsync(SimulatedTv.PingMessage(value));
                await tv.UntilAsync(t => t.LastPong == value, "the answer to a ping");
            }
        }

        public async ValueTask DisposeAsync()
        {
            HandleKeys();
            await plugin.DisposeAsync();
            await tv.DisposeAsync();
            host.Dispose();
        }
    }

    public static TheoryData<OwnReport, bool, bool> MuteCases()
    {
        var cases = new TheoryData<OwnReport, bool, bool>();
        foreach (var own in Enum.GetValues<OwnReport>())
            foreach (var wanted in new[] { true, false })
                foreach (var now in new[] { true, false })
                    cases.Add(own, wanted, now);
        return cases;
    }

    [Theory]
    [MemberData(nameof(MuteCases))]
    public async Task Mute_ends_as_wanted_whenever_the_TV_tells_its_volume_on_its_own(OwnReport own, bool wanted, bool mutedNow)
    {
        await using var night = await Night.FallsAsync(10, muted: wanted, 10, mutedNow);

        var command = night.SwitchOnAndMuteAsync(wanted);
        await night.PlayAsync(own);
        await night.FinishAsync(command);

        night.Tv.IsMuted.Should().Be(wanted);
        if (own is OwnReport.BeforeTheKey) night.VolumeKeys.Should().Be(wanted == mutedNow ? 0 : 1);
    }

    [Theory]
    [InlineData(OwnReport.BeforeTheKey, 10, 10)]
    [InlineData(OwnReport.BeforeTheKey, 14, 10)]
    [InlineData(OwnReport.WhileTheKeyWaits, 10, 10)]
    [InlineData(OwnReport.WhileTheKeyWaits, 8, 10)]
    [InlineData(OwnReport.WhileTheKeyWaits, 14, 10)]
    [InlineData(OwnReport.AfterTheKey, 10, 10)]
    [InlineData(OwnReport.AfterTheKey, 14, 10)]
    [InlineData(OwnReport.Never, 10, 10)]
    [InlineData(OwnReport.Never, 8, 10)]
    public async Task The_volume_ends_as_wanted_whenever_the_TV_tells_it_on_its_own(OwnReport own, int levelNow, int wanted)
    {
        await using var night = await Night.FallsAsync(wanted, muted: false, levelNow, mutedLater: false);

        var command = night.SwitchOnAndSetAsync(wanted);
        await night.PlayAsync(own);
        await night.FinishAsync(command);

        night.Tv.Level.Should().Be(wanted);
        if (own is OwnReport.BeforeTheKey) night.VolumeKeys.Should().Be(Math.Abs(levelNow - wanted));
    }

    [Fact]
    public async Task A_command_soon_after_the_wake_is_not_misled_by_a_late_report()
    {
        await using var night = await Night.FallsAsync(10, muted: false, 10, mutedLater: false);
        await night.SendAsync(Tv.Power(true));
        await night.TellVolumeAsync();

        var command = night.SendAsync(Tv.Volume(20));
        var pressed = night.Tv.UntilAsync(_ => night.VolumeKeys == 1, "the first volume key");
        var quiet = night.Clock.WhenArmedWithinAsync(Times.Quiet, Times.Quiet);
        if (await Task.WhenAny(pressed, quiet) == quiet) night.Clock.Advance(await quiet);
        await pressed;
        await night.TellVolumeAsync();
        night.HandleKeys();
        await night.FinishAsync(command);
        await night.UntilEveryKeyIsHandledAsync();

        night.Tv.Level.Should().Be(12);
    }

    [Fact]
    public async Task A_report_that_contradicts_the_mute_key_leaves_the_outcome_open()
    {
        await using var night = await Night.FallsAsync(10, muted: false, 10, mutedLater: false);
        var command = night.SwitchOnAndMuteAsync(true);
        await night.Host.StateAsync(s => s.IsOn is true, "the TV on");
        await night.TellVolumeAsync();
        var quiet = night.Clock.WhenArmedWithinAsync(Times.Quiet, Times.Quiet);
        if (await Task.WhenAny(command, quiet) == quiet) night.Clock.Advance(await quiet);
        await night.Tv.UntilAsync(_ => night.VolumeKeys == 1, "the mute key");
        await night.HandleTheKeyAsync();
        night.Tv.ChangeQuietly(10, false);
        await night.TellVolumeAsync();

        var act = () => night.FinishAsync(command);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*may have been carried out*");
    }

    [Fact]
    public async Task A_volume_that_never_comes_to_rest_leaves_the_outcome_open()
    {
        await using var night = await Night.FallsAsync(10, muted: true, 10, mutedLater: true);
        night.HandleKeys();
        var command = night.SwitchOnAndMuteAsync(true);
        await night.Host.StateAsync(s => s.IsOn is true, "the TV on");

        for (var i = 0; i < 12 && !command.IsCompleted; i++)
        {
            await night.TellVolumeAsync();
            await Task.WhenAny(command, night.Clock.WhenArmedWithinAsync(Times.Quiet, Times.Quiet));
            night.Clock.Advance(Times.Quiet * 0.9);
        }

        await command.Awaiting(c => c).Should().ThrowAsync<TimeoutException>().WithMessage("*may have been carried out*");
        night.VolumeKeys.Should().Be(0);
    }

    [Theory]
    [InlineData(2.0, 0.5, true)]
    [InlineData(2.0, 1.5, false)]
    [InlineData(0.5, 0.5, false)]
    public async Task What_the_TV_tells_in_standby_counts_only_just_before_it_reports_on(double afterOff, double beforeOn, bool counts)
    {
        await using var night = await Night.FallsAsync(10, muted: false, 10, mutedLater: false);

        night.Clock.Advance(TimeSpan.FromSeconds(afterOff));
        await night.Tv.OpenAppAsync("com.example.radio");
        await night.TellVolumeAsync();
        night.Clock.Advance(TimeSpan.FromSeconds(beforeOn));
        await night.Tv.SwitchAsync(true);
        var woken = await night.Host.StateAsync(s => s.IsOn is true, "the TV on");

        woken.AppId().Should().Be(counts ? "com.example.radio" : null);
    }

    [Fact]
    public async Task An_app_the_TV_tells_after_the_wake_is_the_open_one()
    {
        await using var night = await Night.FallsAsync(10, muted: false, 10, mutedLater: false);
        await night.Tv.SwitchAsync(true);
        var woken = await night.Host.StateAsync(s => s.IsOn is true, "the TV on");

        await night.Tv.OpenAppAsync("com.example.radio");
        var told = await night.Host.StateAsync(s => s.AppId() is not null, "the app");

        woken.AppId().Should().BeNull();
        told.Source.Should().Be("Radio");
    }
}
