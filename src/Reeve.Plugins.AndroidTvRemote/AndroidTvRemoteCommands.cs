using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;
using Reeve.Plugins.AndroidTvRemote.Protocol;

namespace Reeve.Plugins.AndroidTvRemote;

internal sealed class AndroidTvRemoteCommands(RemoteLink link, AndroidTvRemoteSettings settings, AndroidTvRemoteCommandTimes times, TimeProvider clock)
{
    private const int MostStuckPresses = 3;

    public IReadOnlyList<Func<CancellationToken, Task>> Plan(DeviceCommand command)
    {
        var reader = new DeviceCommandReader(command);
        var steps = new List<Func<CancellationToken, Task>>();
        var power = reader.GetToggle(AndroidTvRemoteDeviceModel.IsOnKey);
        if (power is true) steps.Add(ct => SwitchAsync(true, ct));
        if (reader.GetOpenEnumText(AndroidTvRemoteDeviceModel.SourceKey) is { } source)
        {
            var app = settings.Apps.FirstOrDefault(known => known.Name == source)
                ?? throw new InvalidOperationException($"No app named '{source}' is in the configuration of this instance.");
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

    private async Task MuteAsync(bool muted, CancellationToken ct)
    {
        if (!link.State.VolumeIsCurrent) await PressForVolumeAsync(AndroidTvRemoteKeys.VolumeMute, ct).ConfigureAwait(false);
        if (link.State.IsMuted == muted) return;
        await ConfirmAsync(
            () => link.PressAsync(AndroidTvRemoteKeys.VolumeMute, KeyAction.Press), state => state.IsMuted == muted, times.Report,
            muted ? "that it is muted" : "that it is no longer muted", ct).ConfigureAwait(false);
    }

    private async Task SetVolumeAsync(double percent, CancellationToken ct)
    {
        var start = clock.GetTimestamp();
        if (!link.State.VolumeIsCurrent) await PressForVolumeAsync(KeyTowards(TargetLevel(percent)), ct).ConfigureAwait(false);
        var target = TargetLevel(percent);
        var up = target > link.State.Level;
        var stuck = 0;
        while (up ? link.State.Level < target : link.State.Level > target)
        {
            var before = link.State;
            if (stuck == MostStuckPresses || clock.GetElapsedTime(start) >= times.Volume)
                throw new TimeoutException($"The volume of the TV stopped at {before.Level} of {before.MaxLevel}, before it reached {target}.");
            await PressForVolumeAsync(up ? AndroidTvRemoteKeys.VolumeUp : AndroidTvRemoteKeys.VolumeDown, ct).ConfigureAwait(false);
            if (!link.State.HasVolume)
                throw new TimeoutException($"The TV stopped telling its volume before it reached {target}. It was last at {before.Level} of {before.MaxLevel}.");
            target = TargetLevel(percent);
            stuck = link.State.Level == before.Level ? stuck + 1 : 0;
        }
    }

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
        var held = false;
        await send().ConfigureAwait(false);
        var told = await link.WaitAsync(state => (held |= holds(state)) || state.Refusals > refusals, limit, ct).ConfigureAwait(false);
        if (held || (told && await link.WaitAsync(holds, times.AfterAnError, ct).ConfigureAwait(false))) return;
        if (told) throw new InvalidOperationException($"The TV answered with an error and did not report {what}.");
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

    public TimeSpan AfterAnError { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan Volume { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan Hold { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan BetweenKeys { get; init; } = TimeSpan.FromMilliseconds(100);
}
