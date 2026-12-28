using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;
using Reeve.Plugins.AndroidTvRemote.Protocol;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.AndroidTvRemote;

internal sealed class AndroidTvRemoteCommands(RemoteLink link, AndroidTvRemoteSettings settings, AndroidTvRemoteCommandTimes times, TimeProvider clock)
{
    private const int MostStuckPresses = 3;
    private const int MostRounds = 3;

    public IReadOnlyList<Func<CancellationToken, Task>> Plan(DeviceCommand command)
    {
        var reader = new DeviceCommandReader(command);
        var steps = new List<Func<CancellationToken, Task>>();
        var power = reader.GetToggle(AndroidTvRemoteDeviceModel.IsOnKey);
        if (power is true) steps.Add(ct => SwitchAsync(true, ct));
        if (reader.GetOpenEnumText(AndroidTvRemoteDeviceModel.SourceKey) is { } source)
        {
            var app = settings.Apps.FirstOrDefault(known => known.Name == source)
                ?? throw new InvalidOperationException($"No app named '{RefusalText.Clean(source, 80)}' is in the configuration of this instance.");
            RequireAppLinks();
            RequireOn(power);
            steps.Add(ct => OpenAsync(app, ct));
        }

        if (reader.GetNumber(AndroidTvRemoteDeviceModel.VolumeKey) is { } percent)
        {
            RequireOn(power);
            RequireVolume();
            steps.Add(ct => SetVolumeAsync(percent, ct));
        }

        if (reader.GetToggle(AndroidTvRemoteDeviceModel.IsMutedKey) is { } muted)
        {
            RequireOn(power);
            RequireVolume();
            steps.Add(ct => MuteAsync(muted, ct));
        }

        if (reader.GetTokenWire(AndroidTvRemoteDeviceModel.CommandKey, AndroidTvRemoteDeviceModel.CommandKeys) is { } key)
            steps.Add(_ => link.PressAsync(AndroidTvRemoteKeys.ByName[key], KeyAction.Press));
        if (power is false) steps.Add(ct => SwitchAsync(false, ct));
        if (steps.Count == 0) throw new InvalidOperationException("The command carries no value an Android TV accepts.");
        RequireKeys();
        return steps;
    }

    public async Task PressAsync(IReadOnlyList<int> keys, bool hold, CancellationToken ct)
    {
        RequireKeys();
        for (var i = 0; i < keys.Count; i++)
        {
            if (i > 0) await Task.Delay(times.BetweenKeys, clock, ct).ConfigureAwait(false);
            if (hold) await HoldAsync(keys[i], ct).ConfigureAwait(false);
            else await link.PressAsync(keys[i], KeyAction.Press).ConfigureAwait(false);
        }
    }

    private async Task HoldAsync(int key, CancellationToken ct)
    {
        await link.HoldAsync(key).ConfigureAwait(false);
        await Task.Delay(times.Hold, clock, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await link.ReleaseAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    public Task LaunchAsync(TvApp app, CancellationToken ct)
    {
        RequireAppLinks();
        RequireOn(power: null);
        return OpenAsync(app, ct);
    }

    private async Task OpenAsync(TvApp app, CancellationToken ct)
    {
        if (app.Package is not { } package || !link.Features.HasFlag(TvFeatures.CurrentApp))
        {
            await link.OpenAsync(app.Target).ConfigureAwait(false);
            return;
        }

        await ConfirmAsync(() => link.OpenAsync(app.Target), state => state.App == package, times.Launch, "that the app is open", ct).ConfigureAwait(false);
    }

    private async Task SwitchAsync(bool on, CancellationToken ct)
    {
        if (link.State.IsOn == on) return;
        await ConfirmAsync(
            () => link.PressAsync(AndroidTvRemoteKeys.Power, KeyAction.Press), state => state.IsOn == on, times.Power,
            on ? "that it is on" : "that it is off", ct).ConfigureAwait(false);
    }

    private bool JustWoken => !link.State.VolumeIsCurrent || (link.State.WokenAt is { } at && link.Elapsed - at < times.AfterWake);

    private async Task MuteAsync(bool muted, CancellationToken ct)
    {
        var settles = JustWoken;
        if (settles) await HearVolumeAsync(AndroidTvRemoteKeys.VolumeMute, ct).ConfigureAwait(false);
        if (link.State.IsMuted == muted) return;
        await ConfirmAsync(
            () => link.PressAsync(AndroidTvRemoteKeys.VolumeMute, KeyAction.Press), state => state.IsMuted == muted, times.Report,
            muted ? "that it is muted" : "that it is no longer muted", ct).ConfigureAwait(false);
        if (!settles) return;
        await SettleAsync(ct).ConfigureAwait(false);
        if (link.State.IsMuted != muted) throw Unsettled();
    }

    private async Task SetVolumeAsync(double percent, CancellationToken ct)
    {
        var settles = JustWoken;
        if (settles) await HearVolumeAsync(KeyTowards(TargetLevel(percent)), ct).ConfigureAwait(false);
        var start = clock.GetTimestamp();
        for (var round = 0; round < MostRounds; round++)
        {
            var step = await StepToAsync(percent, start, ct).ConfigureAwait(false);
            if (!settles) return;
            await SettleAsync(ct).ConfigureAwait(false);
            if (Math.Abs((long)link.State.Level - TargetLevel(percent)) < Math.Max(1, step)) return;
        }

        throw Unsettled();
    }

    private async Task<long> StepToAsync(double percent, long start, CancellationToken ct)
    {
        var target = TargetLevel(percent);
        var up = target > link.State.Level;
        var stuck = 0;
        long step = 0;
        while (up ? link.State.Level < target : link.State.Level > target)
        {
            var before = link.State;
            if (stuck == MostStuckPresses || clock.GetElapsedTime(start) >= times.Volume)
                throw new TimeoutException($"The volume of the TV stopped at {before.Level} of {before.MaxLevel}, before it reached {target}.");
            await PressForVolumeAsync(up ? AndroidTvRemoteKeys.VolumeUp : AndroidTvRemoteKeys.VolumeDown, ct).ConfigureAwait(false);
            if (!link.State.HasVolume)
                throw new TimeoutException($"The TV stopped telling its volume before it reached {target}. It was last at {before.Level} of {before.MaxLevel}.");
            target = TargetLevel(percent);
            step = Math.Abs((long)link.State.Level - before.Level);
            stuck = step == 0 ? stuck + 1 : 0;
        }

        return step;
    }

    private async Task HearVolumeAsync(int key, CancellationToken ct)
    {
        if (await link.WaitAsync(state => state.VolumeIsCurrent, times.OwnReport, ct).ConfigureAwait(false) is null)
            await PressForVolumeAsync(key, ct).ConfigureAwait(false);
        await SettleAsync(ct).ConfigureAwait(false);
    }

    private async Task SettleAsync(CancellationToken ct)
    {
        var start = clock.GetTimestamp();
        while (true)
        {
            var reports = link.State.VolumeReports;
            if (await link.WaitAsync(state => state.VolumeReports > reports, times.Quiet, ct).ConfigureAwait(false) is null) break;
            if (clock.GetElapsedTime(start) >= times.Settling) throw Unsettled();
        }

        if (!link.State.VolumeIsCurrent || !link.State.HasVolume) throw Unsettled();
    }

    private static TimeoutException Unsettled() =>
        new("The TV reports its volume differently each time, so the outcome is not known. The command may have been carried out.");

    private Task PressForVolumeAsync(int key, CancellationToken ct)
    {
        var reports = link.State.VolumeReports;
        return ConfirmAsync(
            () => link.PressAsync(key, KeyAction.Press), state => state.VolumeReports > reports, times.Report, "a new volume", ct);
    }

    private int KeyTowards(uint target) =>
        target > link.State.Level || link.State.Level == 0 ? AndroidTvRemoteKeys.VolumeUp : AndroidTvRemoteKeys.VolumeDown;

    private uint TargetLevel(double percent) =>
        (uint)Math.Round(Math.Clamp(percent, 0, 100) * link.State.MaxLevel / 100, MidpointRounding.AwayFromZero);

    private async Task ConfirmAsync(Func<Task> send, Func<TvState, bool> holds, TimeSpan limit, string what, CancellationToken ct)
    {
        var refusals = link.State.Refusals;
        await send().ConfigureAwait(false);
        var seen = await link.WaitAsync(state => holds(state) || state.Refusals > refusals, limit, ct).ConfigureAwait(false);
        if (seen is not null)
        {
            if (holds(seen) || await link.WaitAsync(holds, times.AfterAnError, ct).ConfigureAwait(false) is not null) return;
            throw new InvalidOperationException($"The TV answered with an error and did not report {what}.");
        }

        throw new TimeoutException($"The TV did not report {what} within {limit.TotalSeconds:0} seconds. The command may have been carried out.");
    }

    private void RequireOn(bool? power)
    {
        if (link.State.IsOn is false && power is not true)
            throw new InvalidOperationException("The TV is in standby, so the command was not sent. Switch the TV on first.");
    }

    private void RequireKeys()
    {
        if (!link.Features.HasFlag(TvFeatures.Keys))
            throw new InvalidOperationException("The TV does not offer keys to Reeve. Clear the storage of its app Android TV Remote Service and pair it again.");
    }

    private void RequireAppLinks()
    {
        if (!link.Features.HasFlag(TvFeatures.AppLinks))
            throw new InvalidOperationException("The TV does not offer to open apps. Clear the storage of its app Android TV Remote Service and pair it again.");
    }

    private void RequireVolume()
    {
        if (!link.State.HasVolume)
            throw new InvalidOperationException("The TV does not tell its volume now, so volume and mute cannot be set. The keys volumeUp, volumeDown and mute may work.");
    }
}

internal sealed record AndroidTvRemoteCommandTimes
{
    public static readonly AndroidTvRemoteCommandTimes Default = new();

    public TimeSpan Power { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan Launch { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan Report { get; init; } = TimeSpan.FromSeconds(3);

    public TimeSpan OwnReport { get; init; } = TimeSpan.FromSeconds(3);

    public TimeSpan Quiet { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan Settling { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan AfterWake { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan AfterAnError { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan Volume { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan Hold { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan BetweenKeys { get; init; } = TimeSpan.FromMilliseconds(100);
}
