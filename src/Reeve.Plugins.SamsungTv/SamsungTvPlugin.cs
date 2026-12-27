using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAuthoring.Commands;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.SamsungTv;

internal sealed partial class SamsungTvPlugin : IInputPlugin, IPluginDiagnostics
{
    internal const string MissingEgress = "The plugin has no http.outbound permission, so it cannot reach the TV.";
    internal const string PairingRefusedIssue = "PAIRING_REFUSED";
    internal const string NotLetInIssue = "NOT_LET_IN";
    internal const string SendKeyCommand = "sendKey";
    internal const int FramePowerOffPresses = 40;

    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly IHttpEgress? egress;
    private readonly ISettingsStoreAccess? settingsAccess;
    private readonly SamsungTvSettings? settings;
    private readonly string? configurationError;
    private readonly SemaphoreSlim gate = new(1, 1);

    private HttpClient? http;
    private CancellationTokenSource? cts;
    private Task? loop;
    private IPluginConnectionLease? lease;
    private SamsungTvChannel? channel;
    private SamsungTvRenderingControl? renderingControl;
    private SamsungTvDeviceInfo? lastInfo;
    private IReadOnlyList<SamsungTvApp>? apps;
    private string? token;
    private string? declared;
    private DateTimeOffset? powerOffUntil;
    private volatile string? refusal;
    private volatile bool isOn;
    private volatile string? absence;
    private volatile string? stranger;
    private DateTimeOffset askAgainAt;
    private bool onlineReported;
    private bool refusedReported;
    private bool? notLetInReported;
    private volatile bool unanswered;
    private volatile bool stopped;
    private int disposed;

    internal TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);
    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);
    internal TimeSpan AppListWait { get; set; } = TimeSpan.FromSeconds(3);
    internal TimeSpan KeyDelay { get; set; } = TimeSpan.FromMilliseconds(300);
    internal TimeSpan FramePowerOffPressInterval { get; set; } = TimeSpan.FromMilliseconds(100);
    internal TimeSpan PowerOffSettleTime { get; set; } = TimeSpan.FromSeconds(15);
    internal TimeSpan AskAgainInterval { get; set; } = TimeSpan.FromMinutes(5);
    internal TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(20);
    internal Func<WebSocket, WebSocket>? WrapSocket { get; init; }
    internal int WakePort { get; set; } = WakeOnLan.DefaultPort;
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    internal SamsungTvPorts Ports { get; init; } = SamsungTvPorts.Default;

    private bool IsRefused => refusal is not null;

    private bool IsSwitchingOff => powerOffUntil is { } until && Clock.GetUtcNow() < until;

    public SamsungTvPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.host = host;
        logger = host.Logger;
        ownership = host.TryGet<IPluginConnectionOwnership>();
        egress = host.TryGet<IHttpEgress>();
        settingsAccess = host.TryGet<ISettingsStoreAccess>();
        if (!SamsungTvSettings.TryParse(config, out settings, out configurationError)) return;
        token = settings!.Token;
    }

    public bool SupportsTypedCommands => true;

    private bool IsFollower => ownership is not null && lease is null;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (settings is null)
        {
            LogNotStarted(logger, instanceId, configurationError!);
            return Task.CompletedTask;
        }
        if (egress is null)
        {
            LogNotStarted(logger, instanceId, MissingEgress);
            return Task.CompletedTask;
        }

        http = egress.CreateHttpClient(new PluginHttpClientOptions { Timeout = SamsungTvPluginFactory.HttpTimeout });
        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stop = cts.Token;
        loop = Task.Run(() => RunAsync(stop), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RefreshAsync(ct).ConfigureAwait(false);
                var jitter = IsFollower ? Random.Shared.NextDouble() * PollInterval.TotalMilliseconds / 2 : 0;
                await Task.Delay(PollInterval + TimeSpan.FromMilliseconds(jitter), Clock, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (cts is not { } running || stopped) return;
        if (IsFollower)
        {
            await ownership!.TriggerResyncOnHolderAsync(settings!.DeviceId, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, running.Token);
        try
        {
            await RefreshAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopped && !cancellationToken.IsCancellationRequested)
        {
        }
    }

    internal Task WhenChannelClosedAsync() => channel?.Closed ?? Task.CompletedTask;

    internal bool HoldsLease => lease is not null;

    internal async Task RefreshAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!stopped && await HoldsDeviceAsync(ct).ConfigureAwait(false))
                await RefreshHeldAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogRefreshFailed(logger, ex, instanceId);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> HoldsDeviceAsync(CancellationToken ct)
    {
        if (ownership is null) return true;
        if (lease is null)
        {
            var acquired = await ownership.TryAcquireAsync(settings!.DeviceId, ct).ConfigureAwait(false);
            if (acquired is null) return false;
            lease = acquired;
            await ReadSavedTokenAsync(ct).ConfigureAwait(false);
            return true;
        }

        bool owned;
        try
        {
            owned = await lease.IsStillOwnedAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogLeaseProbeFailed(logger, ex, instanceId);
            owned = false;
        }
        if (owned) return true;

        LogLeaseLost(logger, instanceId);
        await CloseChannelAsync().ConfigureAwait(false);
        ForgetTv();
        var lost = lease;
        lease = null;
        await lost.DisposeAsync().ConfigureAwait(false);
        return false;
    }

    private void ForgetTv()
    {
        declared = null;
        onlineReported = false;
        refusal = null;
        refusedReported = false;
        notLetInReported = null;
        unanswered = false;
        stranger = null;
        absence = null;
        isOn = false;
    }

    private async Task ReadSavedTokenAsync(CancellationToken ct)
    {
        if (settingsAccess is null) return;
        try
        {
            var saved = await settingsAccess.WithSettingsStoreAsync(
                (store, c) => store.GetInstanceConfigAsync(instanceId, c), ct).ConfigureAwait(false);
            if (saved.TryGetValue(SamsungTvSettings.TokenKey, out var stored) && !string.IsNullOrWhiteSpace(stored)) token = stored.Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogTokenNotRead(logger, ex, instanceId);
        }
    }

    private async Task RefreshHeldAsync(CancellationToken ct)
    {
        var on = !IsRefused && await ReadPowerAsync(askNow: false, ct).ConfigureAwait(false);
        if (IsRefused)
        {
            if (!refusedReported) await ReportRefusedAsync(ct).ConfigureAwait(false);
            return;
        }

        int? volume = null;
        bool? muted = null;
        if (on)
        {
            await LearnAppsAsync(ct).ConfigureAwait(false);
            (volume, muted) = await ReadVolumeAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await CloseChannelAsync().ConfigureAwait(false);
        }

        isOn = on;
        await ReportNotLetInAsync(on && unanswered, ct).ConfigureAwait(false);
        await PublishAsync(new SamsungTvState(on, volume, muted), ct).ConfigureAwait(false);
    }

    private async Task<bool> ReadPowerAsync(bool askNow, CancellationToken ct)
    {
        if (IsSwitchingOff) return false;
        powerOffUntil = null;

        var info = await ReadDeviceInfoAsync(http!, settings!.Host, Ports.Plain, ct).ConfigureAwait(false);
        absence = info is null ? $"The TV at {settings.Host} does not answer." : null;
        stranger = info is not null && !settings.IsSameTv(info)
            ? $"Another TV answers at {settings.Host} than the one that was paired. Correct the address by editing the instance."
            : null;
        if (stranger is not null)
        {
            unanswered = false;
            return false;
        }

        if (info is not null) lastInfo = info;
        if (lastInfo?.PowerState is null) return await EnsureChannelAsync(ct).ConfigureAwait(false);
        if (info is not { IsOn: true })
        {
            unanswered = false;
            return false;
        }
        if (askNow || !unanswered || Clock.GetUtcNow() >= askAgainAt) await EnsureChannelAsync(ct).ConfigureAwait(false);
        return true;
    }

    internal static async Task<SamsungTvDeviceInfo?> ReadDeviceInfoAsync(HttpClient http, string host, int port, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(SamsungTvProtocol.DeviceInfoUri(host, port), ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return SamsungTvProtocol.ParseDeviceInfo(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    private async Task<bool> EnsureChannelAsync(CancellationToken ct)
    {
        if (channel is { IsAlive: true }) return true;
        await CloseChannelAsync().ConfigureAwait(false);
        if (IsRefused) return false;

        var endpoint = new ChannelEndpoint(settings!.Host, Ports.For(settings.Tls), settings.Tls, KeepAlive, WrapSocket);
        var opened = await SamsungTvChannel.OpenAsync(endpoint, token, ConnectTimeout, ConnectTimeout, ct).ConfigureAwait(false);
        switch (opened.Status)
        {
            case ChannelOpenStatus.Connected:
                channel = opened.Channel;
                unanswered = false;
                await AdoptTokenAsync(opened.Token, ct).ConfigureAwait(false);
                await ClearIssueAsync(ct).ConfigureAwait(false);
                return true;
            case ChannelOpenStatus.Unauthorized:
                refusal = $"The TV at {settings.Host} does not accept Reeve any more. Allow Reeve in the TV's Device Connection Manager, then edit the instance to pair it again.";
                return false;
            case ChannelOpenStatus.TimedOut:
                unanswered = true;
                askAgainAt = Clock.GetUtcNow() + AskAgainInterval;
                LogChannelNotOpened(logger, instanceId, settings.Host, opened.Reason ?? "unknown");
                return false;
            default:
                unanswered = false;
                LogChannelNotOpened(logger, instanceId, settings.Host, opened.Reason ?? "unknown");
                return false;
        }
    }

    private async Task AdoptTokenAsync(string? issued, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(issued) || issued == token) return;
        token = issued;
        if (settingsAccess is null)
        {
            LogTokenNotSaved(logger, instanceId);
            return;
        }
        try
        {
            await settingsAccess.WithSettingsStoreAsync(async (store, c) =>
            {
                var config = new Dictionary<string, string>(await store.GetInstanceConfigAsync(instanceId, c).ConfigureAwait(false), StringComparer.Ordinal)
                {
                    [SamsungTvSettings.TokenKey] = issued,
                };
                await store.SaveInstanceConfigAsync(instanceId, config, [SamsungTvSettings.TokenKey], Clock.GetUtcNow(), c).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
            LogTokenSaved(logger, instanceId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogTokenSaveFailed(logger, ex, instanceId);
        }
    }

    private async Task LearnAppsAsync(CancellationToken ct)
    {
        if (channel is not { IsAlive: true } open) return;
        try
        {
            if (!open.AppsRequested)
                await open.RequestAppsAsync(apps is null ? AppListWait : TimeSpan.Zero, Clock, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            LogChannelNotOpened(logger, instanceId, settings!.Host, ex.Message);
        }
        if (open.Apps is { } learned) apps = learned;
    }

    private async Task<(int? Volume, bool? Muted)> ReadVolumeAsync(CancellationToken ct)
    {
        if (!settings!.HasRenderer) return (null, null);
        try
        {
            renderingControl ??= await SamsungTvRenderingControl.ResolveAsync(http!, new Uri(settings.UpnpLocation), ct).ConfigureAwait(false);
            if (renderingControl is null) return (null, null);
            return (await renderingControl.GetVolumeAsync(ct).ConfigureAwait(false), await renderingControl.GetMuteAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            LogVolumeNotRead(logger, instanceId, ex.Message);
            return (null, null);
        }
    }

    private async Task PublishAsync(SamsungTvState state, CancellationToken ct)
    {
        var sources = SamsungTvDeviceModel.Sources(apps);
        var hasVolume = renderingControl is not null;
        var device = settings!;
        var shape = $"{hasVolume}|{string.Join('\u001f', sources)}";
        if (shape != declared && (declared is not null || state.IsOn))
        {
            await host.DeviceEvents.DeviceDiscoveredAsync(
                SamsungTvDeviceModel.Discovered(device.DeviceId, device.Name, sources, hasVolume), ct).ConfigureAwait(false);
            await host.DeviceEvents.DeviceCapabilitiesChangedAsync(
                device.DeviceId, SamsungTvDeviceModel.Descriptor(sources, hasVolume), ct).ConfigureAwait(false);
            declared = shape;
        }
        if (!onlineReported)
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(device.DeviceId, true, ct).ConfigureAwait(false);
            onlineReported = true;
        }
        await host.DeviceEvents.DeviceStateChangedAsync(
            device.DeviceId, SamsungTvDeviceModel.Canonical(device.DeviceId, device.Name, state), null, ct).ConfigureAwait(false);
    }

    private async Task ReportRefusedAsync(CancellationToken ct)
    {
        isOn = false;
        await host.DeviceEvents.DeviceAvailabilityChangedAsync(settings!.DeviceId, false, ct).ConfigureAwait(false);
        onlineReported = false;
        refusedReported = true;
        await host.IssueRegistry.RaiseIssueAsync(
            PairingRefusedIssue, IssueSeverity.Error, RefusedMessage,
            fixHint: "Allow Reeve on the TV, then edit the instance to pair the TV again. You need its remote control.", cancellationToken: ct).ConfigureAwait(false);
    }

    private string RefusedMessage => refusal ?? "";

    private string NotLetInMessage =>
        $"The TV at {settings!.Host} is on but does not let Reeve use its remote control, so only its power, volume and mute are known. Edit the instance to pair it again and accept on its screen.";

    private async Task ReportNotLetInAsync(bool notLetIn, CancellationToken ct)
    {
        if (notLetIn == notLetInReported) return;
        if (notLetIn)
            await host.IssueRegistry.RaiseIssueAsync(
                NotLetInIssue, IssueSeverity.Warning, NotLetInMessage,
                fixHint: "Edit the instance to pair the TV again, and accept Reeve on its screen.", cancellationToken: ct).ConfigureAwait(false);
        else
            await host.IssueRegistry.ClearIssueAsync(NotLetInIssue, ct).ConfigureAwait(false);
        notLetInReported = notLetIn;
    }

    private async Task ClearIssueAsync(CancellationToken ct)
    {
        try
        {
            await host.IssueRegistry.ClearIssueAsync(PairingRefusedIssue, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogRefreshFailed(logger, ex, instanceId);
        }
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        EnsureDevice(deviceSourceId);
        if (!IsFollower && await TryRunHeldAsync(async ct =>
            {
                foreach (var step in Plan(command))
                    await step(ct).ConfigureAwait(false);
                await RefreshAfterCommandAsync(ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false))
            return;

        await HolderCommand.SendAsync(
            ct => ownership!.SendDeviceCommandToHolderAsync(settings!.DeviceId, deviceSourceId, command, ct),
            Subject, "the command", cancellationToken).ConfigureAwait(false);
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        EnsureDevice(deviceSourceId);
        if (!string.Equals(commandName, SendKeyCommand, StringComparison.Ordinal))
            throw new NotSupportedException($"The Samsung TV plugin takes the raw command '{SendKeyCommand}' only.");
        var keys = ReadKeys(payloadJson);
        if (!IsFollower && await TryRunHeldAsync(async ct =>
            {
                for (var i = 0; i < keys.Count; i++)
                {
                    if (i > 0) await Task.Delay(KeyDelay, Clock, ct).ConfigureAwait(false);
                    await SendKeyAsync(SamsungTvProtocol.Click, keys[i], ct).ConfigureAwait(false);
                }
            }, cancellationToken).ConfigureAwait(false))
            return;

        await HolderCommand.SendAsync(
            ct => ownership!.SendDeviceCommandToHolderAsync(settings!.DeviceId, deviceSourceId, commandName, payloadJson, ct),
            Subject, "the keys", cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryRunHeldAsync(Func<CancellationToken, Task> run, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cts!.Token);
        try
        {
            await gate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (IsFollower) return false;
                await run(linked.Token).ConfigureAwait(false);
                return true;
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException) when (stopped && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The Samsung TV plugin was stopped while the command ran. It may have arrived in part.");
        }
    }

    private void EnsureRunning()
    {
        if (stopped)
            throw new InvalidOperationException("The Samsung TV plugin was stopped, so the command was not sent.");
    }

    private async Task RefreshAfterCommandAsync(CancellationToken ct)
    {
        try
        {
            await RefreshHeldAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogRefreshFailed(logger, ex, instanceId);
        }
    }

    internal static IReadOnlyList<string> ReadKeys(string payloadJson)
    {
        const string shape = "The payload of sendKey is {\"key\":\"KEY_HOME\"} or {\"keys\":[\"KEY_1\",\"KEY_ENTER\"]}, with at most 32 keys.";
        JsonNode? payload;
        try
        {
            payload = JsonNode.Parse(payloadJson);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(shape);
        }

        var keys = new List<string>();
        if (payload is JsonObject body)
        {
            if (body["key"] is JsonValue single) keys.Add(single.ToString());
            if (body["keys"] is JsonArray many) keys.AddRange(many.Select(k => k?.ToString() ?? ""));
        }
        if (keys.Count is 0 or > 32) throw new InvalidOperationException(shape);
        if (keys.Find(k => !SamsungTvProtocol.IsKey(k)) is { } wrong)
            throw new InvalidOperationException($"'{wrong}' is not a key of a Samsung remote control. A key looks like KEY_HOME.");
        return keys;
    }

    private List<Func<CancellationToken, Task>> Plan(DeviceCommand command)
    {
        var reader = new DeviceCommandReader(command);
        var steps = new List<Func<CancellationToken, Task>>();

        var power = reader.GetToggle(SamsungTvDeviceModel.IsOnKey);
        if (power is { } on)
            steps.Add(on ? PlanSwitchOn() : SwitchOffAsync);

        if (reader.GetTokenWire(SamsungTvDeviceModel.CommandKey, SamsungTvDeviceModel.CommandKeys) is { } key)
            steps.Add(ct => SendKeyAsync(SamsungTvProtocol.Click, key, ct));

        if (reader.GetNumber(SamsungTvDeviceModel.VolumeKey) is { } percent)
        {
            var control = RequireRenderingControl();
            steps.Add(ct => CallAsync(control.SetVolumeAsync(percent, ct), ct));
        }

        if (reader.GetToggle(SamsungTvDeviceModel.IsMutedKey) is { } muted)
        {
            var control = RequireRenderingControl();
            steps.Add(ct => CallAsync(control.SetMuteAsync(muted, ct), ct));
        }

        if (reader.GetOpenEnumText(SamsungTvDeviceModel.SourceKey) is { } source)
            steps.Add(PlanSource(source));

        if (steps.Count == 0)
            throw new InvalidOperationException("The command carries no value a Samsung TV accepts.");
        if (steps.Count > 1) RefuseWithPowerChange(power);
        return steps;
    }

    private void RefuseWithPowerChange(bool? power)
    {
        if (power is null || (power.Value && isOn)) return;
        throw new InvalidOperationException(
            $"{Subject} takes nothing else while it is being switched on or off, so nothing was sent. Send the power on its own.");
    }

    private Func<CancellationToken, Task> PlanSwitchOn()
    {
        var known = SamsungTvSettings.TryParseMac(settings!.Mac, out var mac);
        if (!known && isOn) return static _ => Task.CompletedTask;
        if (!known)
            throw new InvalidOperationException(
                $"{Subject} told no hardware address when it was paired, so it cannot be switched on over the network.");
        var address = IPAddress.Parse(settings.WakeAddress);
        return async ct =>
        {
            await WakeOnLan.SendAsync(mac, address, WakePort, ct).ConfigureAwait(false);
            powerOffUntil = null;
        };
    }

    private async Task CallAsync(Task call, CancellationToken ct)
    {
        try
        {
            await call.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new InvalidOperationException($"The volume service of {Subject} did not confirm the change. It may not have been made.", ex);
        }
    }

    private Func<CancellationToken, Task> PlanSource(string source)
    {
        if (apps?.FirstOrDefault(a => a.Name == source) is { } app)
            return ct => SendAsync(SamsungTvProtocol.LaunchApp(app), ct);
        if (SamsungTvDeviceModel.KeySources.TryGetValue(source, out var key))
            return ct => SendKeyAsync(SamsungTvProtocol.Click, key, ct);
        throw new InvalidOperationException($"{Subject} has no source or app named '{source}'.");
    }

    private SamsungTvRenderingControl RequireRenderingControl() =>
        renderingControl ?? throw new InvalidOperationException(
            $"{Subject} has not offered its UPnP volume service, so volume and mute cannot be set. It offers it only while it is on.");

    private async Task SwitchOffAsync(CancellationToken ct)
    {
        if (IsSwitchingOff) return;
        if (IsRefused) throw new InvalidOperationException(RefusedMessage);
        if (!await ReadPowerAsync(askNow: true, ct).ConfigureAwait(false))
        {
            if ((refusal ?? stranger) is { } problem) throw new InvalidOperationException(problem);
            return;
        }
        if (lastInfo is { FrameTvSupport: true })
        {
            for (var i = 0; i < FramePowerOffPresses; i++)
            {
                await SendKeyAsync(SamsungTvProtocol.Press, "KEY_POWER", ct).ConfigureAwait(false);
                await Task.Delay(FramePowerOffPressInterval, Clock, ct).ConfigureAwait(false);
            }
            await SendKeyAsync(SamsungTvProtocol.Release, "KEY_POWER", ct).ConfigureAwait(false);
        }
        else
        {
            await SendKeyAsync(SamsungTvProtocol.Click, "KEY_POWER", ct).ConfigureAwait(false);
        }
        powerOffUntil = Clock.GetUtcNow() + PowerOffSettleTime;
        await CloseChannelAsync().ConfigureAwait(false);
    }

    private Task SendKeyAsync(string press, string key, CancellationToken ct) =>
        SendAsync(SamsungTvProtocol.Key(press, key), ct);

    private async Task SendAsync(string message, CancellationToken ct)
    {
        if (IsRefused) throw new InvalidOperationException(RefusedMessage);
        if (IsSwitchingOff)
            throw new InvalidOperationException($"{Subject} is switching off, so the command was not sent.");
        if (channel is not { IsAlive: true }) await ReadPowerAsync(askNow: true, ct).ConfigureAwait(false);
        if (channel is not { IsAlive: true } open)
            throw new InvalidOperationException(
                refusal ?? stranger ?? (unanswered ? NotLetInMessage : $"{Subject} is off or does not answer, so the command was not sent."));
        try
        {
            await open.SendAsync(message, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            await CloseChannelAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"The connection to {Subject} broke while the command was sent. It may not have arrived.", ex);
        }
    }

    private string Subject => $"The TV at {settings!.Host}";

    private void EnsureDevice(string deviceSourceId)
    {
        EnsureRunning();
        if (settings is null)
            throw new InvalidOperationException($"The plugin is not configured: {configurationError}");
        if (egress is null)
            throw new InvalidOperationException(MissingEgress);
        if (http is null || cts is null)
            throw new InvalidOperationException("The Samsung TV plugin is not running.");
        if (!string.Equals(deviceSourceId, settings.DeviceId, StringComparison.Ordinal))
            throw new InvalidOperationException($"This instance controls the TV '{settings.DeviceId}', not '{deviceSourceId}'.");
    }

    private async Task CloseChannelAsync()
    {
        if (Interlocked.Exchange(ref channel, null) is { } open)
            await open.DisposeAsync().ConfigureAwait(false);
    }

    public PluginHealthReport GetHealth()
    {
        var now = Clock.GetUtcNow();
        if (settings is null) return new PluginHealthReport(PluginHealthStatus.NotConfigured, configurationError, now);
        if (egress is null) return new PluginHealthReport(PluginHealthStatus.NotConfigured, MissingEgress, now);
        if (IsRefused) return new PluginHealthReport(PluginHealthStatus.Degraded, RefusedMessage, now);
        if (IsFollower) return new PluginHealthReport(PluginHealthStatus.Healthy, "Another replica holds the connection to the TV, or none does yet.", now);
        if (stranger is { } other) return new PluginHealthReport(PluginHealthStatus.Degraded, other, now);
        if (isOn && unanswered) return new PluginHealthReport(PluginHealthStatus.Degraded, NotLetInMessage, now);
        if (isOn) return new PluginHealthReport(PluginHealthStatus.Healthy, "The TV is on.", now);
        if (unanswered)
            return new PluginHealthReport(PluginHealthStatus.Healthy,
                $"The TV at {settings.Host} is asleep, or it asks on its screen whether Reeve may control it. If it asks, edit the instance to pair it again.", now);
        return new PluginHealthReport(PluginHealthStatus.Healthy,
            $"{absence ?? $"The TV at {settings.Host} is in standby."} That is normal while the TV is off.", now);
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        IReadOnlyDictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["host"] = settings?.Host,
            ["tls"] = settings?.Tls,
            ["model"] = lastInfo?.ModelName ?? settings?.Model,
            ["holdsConnection"] = !IsFollower,
            ["isOn"] = isOn,
            ["channelOpen"] = channel is { IsAlive: true },
            ["pairingRefused"] = IsRefused,
            ["reportsPowerState"] = lastInfo?.PowerState is not null,
            ["frame"] = lastInfo?.FrameTvSupport,
            ["appCount"] = apps?.Count,
            ["volumeService"] = renderingControl is not null,
            ["lastTvError"] = channel?.LastError,
        };
        return Task.FromResult(data);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        stopped = true;
        if (cts is not null) await cts.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (loop is not null) await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        loop = null;
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await CloseChannelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (Interlocked.Exchange(ref lease, null) is { } held)
                await held.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            gate.Release();
        }
        Interlocked.Exchange(ref http, null)?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        cts?.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[samsungtv:{Id}] {Reason} The plugin does not start.")]
    private static partial void LogNotStarted(ILogger logger, Guid id, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[samsungtv:{Id}] refreshing the TV failed.")]
    private static partial void LogRefreshFailed(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[samsungtv:{Id}] the lease probe failed; treating the lease as lost.")]
    private static partial void LogLeaseProbeFailed(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[samsungtv:{Id}] the connection lease was lost; closing the connection so a peer can take the TV.")]
    private static partial void LogLeaseLost(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[samsungtv:{Id}] the remote control of {Host} did not open: {Reason}")]
    private static partial void LogChannelNotOpened(ILogger logger, Guid id, string host, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[samsungtv:{Id}] volume and mute were not read: {Reason}")]
    private static partial void LogVolumeNotRead(ILogger logger, Guid id, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[samsungtv:{Id}] the saved token of the TV could not be read; using the one from the start of the plugin.")]
    private static partial void LogTokenNotRead(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Information, Message = "[samsungtv:{Id}] the TV gave a new token, which was saved.")]
    private static partial void LogTokenSaved(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[samsungtv:{Id}] the TV gave a new token, which is not saved without the settings permission; the TV will ask again after a restart.")]
    private static partial void LogTokenNotSaved(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[samsungtv:{Id}] the new token of the TV could not be saved; the TV will ask again after a restart.")]
    private static partial void LogTokenSaveFailed(ILogger logger, Exception exception, Guid id);
}
