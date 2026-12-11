using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.DLNA;

internal sealed class DlnaRenderer : IAsyncDisposable
{
    private const string InstanceIdArgument = "InstanceID";

    private readonly RendererDescription desc;
    private readonly DlnaSoapInvoker soap;
    private readonly IPluginHostServices host;
    private readonly IPluginConnectionLease? lease;
    private readonly ILogger logger;
    private readonly int volumeMax;
    private readonly TimeProvider timeProvider;
    private readonly Func<Task> onLeaseLost;

    private readonly DlnaStateInputs current = new();
    private readonly SemaphoreSlim stateGate = new(1, 1);

    private volatile bool discoveredEmitted;
    private CancellationTokenSource? loopCts;
    private Task? startTask;
    private CancellationTokenSource? fenceCts;
    private Task? fenceTask;
    private int disposed;

    private volatile bool online;

    internal TimeSpan FenceInterval { get; set; } = TimeSpan.FromSeconds(30);

    public string SourceId => desc.Udn;
    public RendererDescription Description => desc;
    public bool IsOwned => lease is not null;
    public bool Online { get => online; private set => online = value; }
    public string? LastState { get; private set; }

    private bool HasRenderingControl => !string.IsNullOrEmpty(desc.RenderingControlControlUrl);

    public DlnaRenderer(
        RendererDescription desc, DlnaSoapInvoker soap, IPluginHostServices host,
        IPluginConnectionLease? lease,
        ILogger logger, int volumeMax, TimeProvider timeProvider, Func<Task> onLeaseLost)
    {
        this.desc = desc;
        this.soap = soap;
        this.host = host;
        this.lease = lease;
        this.logger = logger;
        this.volumeMax = volumeMax;
        this.timeProvider = timeProvider;
        this.onLeaseLost = onLeaseLost;
    }

    public async Task SendTypedCommandAsync(DeviceCommand command, CancellationToken ct)
    {
        var wire = DlnaCommandTranslator.Translate(command, volumeMax);

        var url = wire.Service == DlnaService.AvTransport
            ? desc.AvTransportControlUrl
            : desc.RenderingControlControlUrl;

        if (string.IsNullOrEmpty(url))
            throw new InvalidOperationException(
                $"DLNA renderer '{desc.Udn}' has no {wire.Service} service for this command.");

        await soap.InvokeAsync(url, wire.Service, wire.Action, ct, wire.Args.ToArray());
    }

    public async Task PollOnceAsync(CancellationToken ct)
    {
        try
        {
            var (local, ti, hasRc) = await ReadRendererStateAsync(ct);

            await stateGate.WaitAsync(ct);
            try
            {
                current.TransportState = local.TransportState;
                current.PositionSeconds = local.PositionSeconds;
                current.DurationSeconds = local.DurationSeconds;
                current.Title = local.Title;
                current.Artist = local.Artist;
                if (hasRc) { current.VolumePercent = local.VolumePercent; current.Muted = local.Muted; }
            }
            finally { stateGate.Release(); }

            await MapAndPushAsync(ti, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[dlna:{Src}] poll failed; marking offline", desc.Udn);
            if (Online)
            {
                await MarkOfflineAsync(ct);
            }
        }
    }

    private async Task<(DlnaStateInputs Inputs, string TransportInfo, bool HasRenderingControl)> ReadRendererStateAsync(CancellationToken ct)
    {
        var local = new DlnaStateInputs();
        var ti = await soap.InvokeAsync(desc.AvTransportControlUrl, DlnaService.AvTransport, "GetTransportInfo", ct, (InstanceIdArgument, "0"));
        local.TransportState = DlnaSoap.ReadResponseValue(ti, "CurrentTransportState");

        var pi = await soap.InvokeAsync(desc.AvTransportControlUrl, DlnaService.AvTransport, "GetPositionInfo", ct, (InstanceIdArgument, "0"));
        local.PositionSeconds = DlnaSoap.ParseUpnpDuration(DlnaSoap.ReadResponseValue(pi, "RelTime"));
        local.DurationSeconds = DlnaSoap.ParseUpnpDuration(DlnaSoap.ReadResponseValue(pi, "TrackDuration"));
        var didl = DlnaSoap.ReadResponseValue(pi, "TrackMetaData");
        var meta = !string.IsNullOrEmpty(didl) ? DlnaSoap.ParseDidlLite(didl) : new DidlMeta(null, null);
        local.Title = meta.Title;
        local.Artist = meta.Artist;

        var hasRc = !string.IsNullOrEmpty(desc.RenderingControlControlUrl);
        if (hasRc)
        {
            var gv = await soap.InvokeAsync(desc.RenderingControlControlUrl, DlnaService.RenderingControl, "GetVolume", ct, (InstanceIdArgument, "0"), ("Channel", "Master"));
            local.VolumePercent = int.TryParse(DlnaSoap.ReadResponseValue(gv, "CurrentVolume"), out var vol)
                ? (volumeMax == 100 ? vol : UnitConverters.VendorBrightnessToPercent(vol, volumeMax))
                : null;
            var gm = await soap.InvokeAsync(desc.RenderingControlControlUrl, DlnaService.RenderingControl, "GetMute", ct, (InstanceIdArgument, "0"), ("Channel", "Master"));
            local.Muted = DlnaSoap.ReadResponseValue(gm, "CurrentMute") is "1" or "true";
        }

        return (local, ti, hasRc);
    }

    private async Task MarkOfflineAsync(CancellationToken ct)
    {
        Online = false;
        try { await host.DeviceEvents.DeviceAvailabilityChangedAsync(desc.Udn, false, ct); }
        catch (Exception inner) when (inner is not OperationCanceledException || !ct.IsCancellationRequested)
        { logger.LogWarning(inner, "[dlna:{Src}] failed to emit offline availability", desc.Udn); }
    }

    private async Task MapAndPushAsync(string? rawPayload, CancellationToken ct)
    {
        await EmitDiscoveryOnceAsync(ct);
        MediaPlayerDevice canonical;
        await stateGate.WaitAsync(ct);
        try { canonical = DlnaStateMapper.Map(Guid.Empty, desc.Udn, desc.FriendlyName, current); }
        finally { stateGate.Release(); }
        LastState = canonical.State;
        if (!Online) { Online = true; await host.DeviceEvents.DeviceAvailabilityChangedAsync(desc.Udn, true, ct); }
        await host.DeviceEvents.DeviceStateChangedAsync(desc.Udn, canonical, rawPayload, ct);
    }

    public Task StartAsync(TimeSpan pollInterval, CancellationToken ct)
    {
        loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = loopCts.Token;
        startTask = Task.Run(async () =>
        {
            if (lease is not null)
            {
                fenceCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                fenceTask = FenceLoopAsync(fenceCts.Token);
            }

            while (!token.IsCancellationRequested)
            {
                await PollOnceAsync(token);
                try { await Task.Delay(pollInterval, timeProvider, token); } catch (OperationCanceledException) { break; }
            }
        }, token);
        return startTask;
    }

    private async Task FenceLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(FenceInterval, timeProvider, ct);

                bool stillOwned;
                try
                {
                    stillOwned = await lease!.IsStillOwnedAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "[dlna:{Src}] ownership probe failed; treating lease as lost.", desc.Udn);
                    stillOwned = false;
                }

                if (!stillOwned)
                {
                    logger.LogWarning(
                        "[dlna:{Src}] ownership lease lost; evicting so a peer can reclaim.", desc.Udn);
                    _ = Task.Run(async () =>
                    {
                        try { await onLeaseLost(); }
                        catch (Exception ex) { logger.LogWarning(ex, "[dlna:{Src}] eviction after lease loss failed", desc.Udn); }
                    }, CancellationToken.None);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[dlna:{Src}] ownership fence loop failed.", desc.Udn);
        }
    }

    private async Task EmitDiscoveryOnceAsync(CancellationToken ct)
    {
        if (discoveredEmitted) return;
        await host.DeviceEvents.DeviceDiscoveredAsync(BuildDiscovered(), ct);
        await host.DeviceEvents.DeviceCapabilitiesChangedAsync(desc.Udn, BuildDescriptor(), ct);
        discoveredEmitted = true;
    }

    private DiscoveredMediaPlayerDevice BuildDiscovered() => new(
        desc.Udn,
        desc.FriendlyName,
        SourceTopic: null,
        State: new DiscoveredEnumFeature("state", "State",
            IsControllable: false, MediaPlayerStateTokens.All),
        Volume: HasRenderingControl
            ? new DiscoveredNumericFeature("volume", "Volume",
                IsControllable: true, MinValue: 0, MaxValue: 100, Step: 1)
            : null,
        IsMuted: HasRenderingControl
            ? new DiscoveredToggleFeature("isMuted", "Muted", IsControllable: true)
            : null,
        Source: new DiscoveredEnumFeature("source", "Source", IsControllable: true, Array.Empty<string>()),
        Command: new DiscoveredEnumFeature("command", "Command",
            IsControllable: true, MediaPlayerCommandTokens.All),
        MediaTitle: new DiscoveredTextFeature("mediaTitle", "Title", IsControllable: false),
        MediaArtist: new DiscoveredTextFeature("mediaArtist", "Artist", IsControllable: false),
        Position: new DiscoveredNumericFeature("position", "Position",
            IsControllable: true, MinValue: 0, MaxValue: null, Step: 1),
        Duration: new DiscoveredNumericFeature("duration", "Duration",
            IsControllable: false, MinValue: 0, MaxValue: null));

    private CapabilityAvailabilityDescriptor BuildDescriptor()
    {
        var b = CanonicalAvailability.For(DeviceType.MediaPlayer)
            .Enum("mediaplayer.state", controllable: false, MediaPlayerStateTokens.All)
            .Text("mediaplayer.mediaTitle", controllable: false)
            .Text("mediaplayer.mediaArtist", controllable: false)
            .Enum("mediaplayer.command", controllable: true, MediaPlayerCommandTokens.All)
            .OpenEnum("mediaplayer.source", controllable: true, Array.Empty<string>())
            .Number("mediaplayer.position", controllable: true, min: 0, max: null, step: 1)
            .Number("mediaplayer.duration", controllable: false, min: 0, max: null, step: null);

        if (HasRenderingControl)
        {
            b.Number("mediaplayer.volume", controllable: true, min: 0, max: 100, step: 1)
             .Toggle("mediaplayer.isMuted", controllable: true);
        }

        return b.Build();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        if (loopCts is not null)
        {
            await loopCts.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        if (startTask is not null)
        {
            await startTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (fenceCts is not null)
        {
            await fenceCts.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (fenceTask is not null)
            {
                await fenceTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            fenceCts.Dispose();
        }

        if (lease is not null)
            await lease.DisposeAsync();

        stateGate.Dispose();

        loopCts?.Dispose();
    }
}
