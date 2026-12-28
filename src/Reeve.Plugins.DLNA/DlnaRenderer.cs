using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.DLNA;

internal sealed partial class DlnaRenderer : IAsyncDisposable
{
    private const string InstanceIdArgument = "InstanceID";
    private const string VolumeKey = "mediaplayer.volume";
    private const int UnknownVolumeMax = 0;

    internal static readonly TimeSpan CheckLifetime = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan LeaseProbeTimeout = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan DocumentTimeout = TimeSpan.FromSeconds(3);
    internal const int VolumeRangeAttempts = 3;
    internal static readonly TimeSpan RangeRetryPeriod = TimeSpan.FromMinutes(5);

    private readonly RendererDescription desc;
    private readonly DlnaSoapInvoker soap;
    private readonly IPluginHostServices host;
    private readonly IPluginConnectionLease? lease;
    private readonly ILogger logger;
    private readonly TimeProvider timeProvider;
    private readonly Func<DlnaRenderer, Task> onLeaseLost;

    private readonly SemaphoreSlim pollGate = new(1, 1);
    private readonly SemaphoreSlim rangeGate = new(1, 1);
    private readonly CancellationTokenSource release = new();
    private readonly CancellationToken released;

    private bool discoveredEmitted;
    private bool otherDeviceReported;
    private bool? announcedOnline;
    private long lastAnswerAt;
    private long checkedAt;
    private long checkTriedAt;
    private long rangeTriedAt;
    private long assumedAt;
    private int rangeReads;
    private CancellationTokenSource? loopCts;
    private Task? loopTask;
    private Task? fenceTask;
    private int disposed;
    private volatile Reach reach;
    private volatile int volumeMax;
    private volatile bool volumeMaxAssumed;

    internal TimeSpan FenceInterval { get; set; } = TimeSpan.FromSeconds(30);
    internal TimeSpan CheckInterval { get; init; } = TimeSpan.FromMinutes(5);

    public string SourceId => desc.Udn;
    public RendererDescription Description => desc;
    public bool IsOwned => lease is not null;
    public bool Online => reach is Reach.Online;
    public bool Offline => reach is Reach.Offline;
    public TimeSpan SilentFor => timeProvider.GetElapsedTime(Interlocked.Read(ref lastAnswerAt));
    public string? LastState { get; private set; }

    private bool HasRenderingControl => !string.IsNullOrEmpty(desc.RenderingControlControlUrl);

    public DlnaRenderer(
        RendererDescription desc, DlnaSoapInvoker soap, IPluginHostServices host,
        IPluginConnectionLease? lease,
        ILogger logger, int? volumeMax, TimeProvider timeProvider, Func<DlnaRenderer, Task> onLeaseLost)
    {
        this.desc = desc;
        this.soap = soap;
        this.host = host;
        this.lease = lease;
        this.logger = logger;
        this.volumeMax = volumeMax ?? UnknownVolumeMax;
        this.timeProvider = timeProvider;
        this.onLeaseLost = onLeaseLost;
        released = release.Token;
        lastAnswerAt = timeProvider.GetTimestamp();
    }

    public async Task SendTypedCommandAsync(DeviceCommand command, CancellationToken ct)
    {
        var wire = DlnaCommandTranslator.Translate(command, VolumeScale);

        var url = wire.Service == DlnaService.AvTransport
            ? desc.AvTransportControlUrl
            : desc.RenderingControlControlUrl;

        if (string.IsNullOrEmpty(url))
            throw new InvalidOperationException(
                $"DLNA renderer '{desc.Udn}' has no {wire.Service} service for this command.");

        await PrepareUnlessReleasedAsync(command, ct);
        await soap.InvokeAsync(url, wire.Service, wire.Action, ct, DlnaCommandTranslator.Translate(command, VolumeScale).Args.ToArray());
    }

    private int VolumeScale => volumeMax == UnknownVolumeMax ? DlnaDocuments.WholePercentScale : volumeMax;

    private async Task PrepareUnlessReleasedAsync(DeviceCommand command, CancellationToken ct)
    {
        using var held = CancellationTokenSource.CreateLinkedTokenSource(ct, released);
        try
        {
            await PrepareAsync(command, held.Token);
            released.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (released.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"DLNA renderer '{desc.Udn}' is being released. The command was not sent.", ex);
        }
    }

    private async Task PrepareAsync(DeviceCommand command, CancellationToken ct)
    {
        if ((!Online || !ElapsedLessThan(CheckLifetime, ref checkedAt)) && await IsTakenOverAsync(ct))
        {
            SetOffline();
            throw new InvalidOperationException($"{TakenOver} The command was not sent.");
        }

        if (command.Values.All(v => v.Key != VolumeKey) || await KnowsVolumeMaxAsync(ct)) return;
        throw new InvalidOperationException(
            $"The volume range of DLNA renderer '{desc.Udn}' could not be read. The command was not sent.");
    }

    private void SetOffline()
    {
        reach = Reach.Offline;
        Interlocked.Exchange(ref checkedAt, 0);
        Interlocked.Exchange(ref checkTriedAt, 0);
    }

    private string TakenOver => $"At the address of DLNA renderer '{desc.Udn}' another device answers.";

    private async Task<bool> IsTakenOverAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref checkTriedAt, timeProvider.GetTimestamp());
        var answering = await WithinLimitAsync(limited => soap.Documents.ReadUdnAsync(desc.DescriptionUrl, logger, limited), ct);
        if (answering is null) return false;
        if (answering != desc.Udn) return true;
        Interlocked.Exchange(ref checkedAt, timeProvider.GetTimestamp());
        return false;
    }

    private bool ElapsedLessThan(TimeSpan span, ref long since) =>
        Interlocked.Read(ref since) is var at and not 0 && timeProvider.GetElapsedTime(at) < span;

    private async Task<bool> KnowsVolumeMaxAsync(CancellationToken ct)
    {
        if (volumeMax == UnknownVolumeMax) await ReadVolumeMaxAsync(ct);
        return volumeMax != UnknownVolumeMax;
    }

    private async Task ReplaceAssumedVolumeMaxAsync(CancellationToken ct)
    {
        if (!volumeMaxAssumed) return;
        if (ElapsedLessThan(RangeRetryPeriod, ref assumedAt) || !ElapsedLessThan(CheckInterval, ref rangeTriedAt))
            await ReadVolumeMaxAsync(ct);
    }

    private async Task ReadVolumeMaxAsync(CancellationToken ct)
    {
        var seen = Volatile.Read(ref rangeReads);
        await rangeGate.WaitAsync(ct);
        try
        {
            if (rangeReads != seen) return;
            Interlocked.Exchange(ref rangeTriedAt, timeProvider.GetTimestamp());
            var read = await WithinLimitAsync(limited => soap.Documents.ReadVolumeMaxAsync(desc, logger, limited), ct);
            var reads = Interlocked.Increment(ref rangeReads);
            if (read is { } max)
            {
                volumeMax = max;
                volumeMaxAssumed = false;
            }
            else if (volumeMax == UnknownVolumeMax && reads >= VolumeRangeAttempts)
            {
                Interlocked.Exchange(ref assumedAt, timeProvider.GetTimestamp());
                volumeMaxAssumed = true;
                volumeMax = DlnaDocuments.WholePercentScale;
            }
        }
        finally
        {
            rangeGate.Release();
        }
    }

    private async Task<T?> WithinLimitAsync<T>(Func<CancellationToken, Task<T?>> read, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(DocumentTimeout, timeProvider);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            return await read(limited.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return default;
        }
    }

    public async Task PollOnceAsync(CancellationToken ct)
    {
        using var held = CancellationTokenSource.CreateLinkedTokenSource(ct, released);
        try
        {
            await pollGate.WaitAsync(held.Token);
            try
            {
                await ReadAndPublishAsync(held.Token);
            }
            finally
            {
                pollGate.Release();
            }
        }
        catch (Exception) when (released.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            LogReleasedWhilePolling(logger, desc.Udn);
        }
    }

    private async Task ReadAndPublishAsync(CancellationToken ct)
    {
        try
        {
            if ((!Online || !ElapsedLessThan(CheckInterval, ref checkTriedAt)) && await IsTakenOverAsync(ct))
                throw new DlnaOtherDeviceException(TakenOver);
            var (reading, rawPayload) = await ReadRendererStateAsync(ct);
            Interlocked.Exchange(ref lastAnswerAt, timeProvider.GetTimestamp());
            otherDeviceReported = false;
            await PublishAsync(reading, rawPayload, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !released.IsCancellationRequested)
        {
            if (ex is DlnaOtherDeviceException && !otherDeviceReported)
            {
                otherDeviceReported = true;
                LogOtherDevice(logger, desc.Udn);
            }

            if (announcedOnline is false)
            {
                LogStillOffline(logger, ex, desc.Udn);
                return;
            }

            await MarkOfflineAsync(ex, ct);
        }
    }

    private async Task<(DlnaStateInputs Reading, string TransportInfo)> ReadRendererStateAsync(CancellationToken ct)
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

        if (HasRenderingControl)
        {
            await ReplaceAssumedVolumeMaxAsync(ct);
            var gv = await soap.InvokeAsync(desc.RenderingControlControlUrl, DlnaService.RenderingControl, "GetVolume", ct, (InstanceIdArgument, "0"), ("Channel", "Master"));
            local.VolumePercent = await KnowsVolumeMaxAsync(ct) && int.TryParse(DlnaSoap.ReadResponseValue(gv, "CurrentVolume"), out var vol)
                ? (volumeMax == 100 ? vol : UnitConverters.VendorBrightnessToPercent(vol, volumeMax))
                : null;
            var gm = await soap.InvokeAsync(desc.RenderingControlControlUrl, DlnaService.RenderingControl, "GetMute", ct, (InstanceIdArgument, "0"), ("Channel", "Master"));
            local.Muted = DlnaSoap.ReadResponseValue(gm, "CurrentMute") is "1" or "true";
        }

        return (local, ti);
    }

    private async Task MarkOfflineAsync(Exception cause, CancellationToken ct)
    {
        SetOffline();
        if (await ProbeLeaseAsync(ct) is not true)
        {
            LogNotReported(logger, cause, desc.Udn);
            return;
        }

        logger.LogWarning(cause, "[dlna:{Src}] poll failed; marking offline", desc.Udn);
        try
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(desc.Udn, false, ct);
            announcedOnline = false;
        }
        catch (Exception inner) when (inner is not OperationCanceledException || !ct.IsCancellationRequested)
        { logger.LogWarning(inner, "[dlna:{Src}] failed to emit offline availability", desc.Udn); }
    }

    private async Task PublishAsync(DlnaStateInputs reading, string? rawPayload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        reach = Reach.Online;
        if (announcedOnline is not true && await ProbeLeaseAsync(ct) is not true) return;

        await EmitDiscoveryOnceAsync(ct);
        var canonical = DlnaStateMapper.Map(Guid.Empty, desc.Udn, desc.FriendlyName, reading);
        LastState = canonical.State;
        if (announcedOnline is not true)
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(desc.Udn, true, ct);
            announcedOnline = true;
        }
        await host.DeviceEvents.DeviceStateChangedAsync(desc.Udn, canonical, rawPayload, ct);
    }

    public Task StartAsync(TimeSpan pollInterval, CancellationToken ct)
    {
        loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct, released);
        var token = loopCts.Token;
        if (lease is not null) fenceTask = Task.Run(() => FenceLoopAsync(token), token);
        loopTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await PollOnceAsync(token);
                    await Task.Delay(pollInterval, timeProvider, token);
                }
                catch (OperationCanceledException) { break; }
            }
        }, token);
        return loopTask;
    }

    private async Task FenceLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(FenceInterval, timeProvider, ct);
                if (await ProbeLeaseAsync(ct) is not false) continue;

                logger.LogWarning(
                    "[dlna:{Src}] ownership lease lost; evicting so a peer can reclaim.", desc.Udn);
                _ = Task.Run(async () =>
                {
                    try { await onLeaseLost(this); }
                    catch (Exception ex) { logger.LogWarning(ex, "[dlna:{Src}] eviction after lease loss failed", desc.Udn); }
                }, CancellationToken.None);
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool?> ProbeLeaseAsync(CancellationToken ct)
    {
        if (lease is null) return true;
        using var limit = new CancellationTokenSource(LeaseProbeTimeout, timeProvider);
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            return await lease.IsStillOwnedAsync(probe.Token).WaitAsync(probe.Token);
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[dlna:{Src}] ownership probe did not answer within {Seconds} s.", desc.Udn, LeaseProbeTimeout.TotalSeconds);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[dlna:{Src}] ownership probe failed; treating lease as lost.", desc.Udn);
            return false;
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

        await release.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (loopTask is not null)
            await loopTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (fenceTask is not null)
            await fenceTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        await pollGate.WaitAsync(CancellationToken.None);
        await ReleaseLeaseAsync();
        loopCts?.Dispose();
        release.Dispose();
    }

    private async Task ReleaseLeaseAsync()
    {
        if (lease is null) return;
        try { await lease.DisposeAsync(); }
        catch (Exception ex)
        { logger.LogWarning(ex, "[dlna:{Src}] releasing the ownership lease failed; a peer can take the renderer once it expires.", desc.Udn); }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[dlna:{Src}] released while it was being polled; nothing is published.")]
    private static partial void LogReleasedWhilePolling(ILogger logger, string src);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[dlna:{Src}] another device answers at the address of this renderer; it stays offline.")]
    private static partial void LogOtherDevice(ILogger logger, string src);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[dlna:{Src}] poll failed; not reported, because the lease is not confirmed")]
    private static partial void LogNotReported(ILogger logger, Exception exception, string src);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[dlna:{Src}] poll failed; still offline")]
    private static partial void LogStillOffline(ILogger logger, Exception exception, string src);
}

internal enum Reach { Unknown, Online, Offline }

internal sealed class DlnaOtherDeviceException(string message) : Exception(message);
