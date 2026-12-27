using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.DLNA;

internal sealed partial class DlnaPlugin : IInputPlugin, IPluginDiagnostics
{
    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly IHttpEgress? egress;

    private readonly bool ssdpScan;
    private readonly string? configurationError;
    private readonly int scanIntervalMinutes;
    private readonly int pollIntervalSeconds;
    private readonly IReadOnlyList<StaticRenderer> staticRenderers;

    private readonly ConcurrentDictionary<string, DlnaRenderer> renderers = new();
    private readonly ConnectionLeaseRetry<ResolvedRenderer> leaseRetry;
    private readonly ConcurrentDictionary<Task, byte> evictions = new();
    private DateTimeOffset? lastSsdpScanAt;
    private System.Net.Http.HttpClient? http;
    private DlnaSoapInvoker? soap;
    private CancellationTokenSource? cts;
    private Task? discoveryLoop;

    internal TimeSpan OwnershipFenceInterval { get; set; } = TimeSpan.FromSeconds(30);

    internal static readonly TimeSpan SilenceBeforeDrop = TimeSpan.FromHours(24);
    internal static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(10);
    internal DlnaHostGuard HostGuard { get; init; } = DlnaHostGuard.Default;
    internal Func<CancellationToken, Task<IReadOnlyList<string>>> SsdpSearch { get; init; } = DlnaDiscoveryService.SearchLanAsync;

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal TimeSpan LeaseRetryInterval
    {
        get => leaseRetry.Interval;
        set => leaseRetry.Interval = value;
    }

    public DlnaPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.host = host;
        this.logger = host.Logger;
        this.ownership = host.TryGet<IPluginConnectionOwnership>();
        this.egress = host.TryGet<IHttpEgress>();
        leaseRetry = new ConnectionLeaseRetry<ResolvedRenderer>(TryConnectAsync, logger, $"dlna:{instanceId}");

        var discoveryMode = config.TryGetValue(DlnaPluginFactory.DiscoveryModeKey, out var dm) && !string.IsNullOrWhiteSpace(dm)
            ? dm
            : DlnaPluginFactory.DiscoveryModeBoth;
        ssdpScan = discoveryMode is DlnaPluginFactory.DiscoveryModeBoth;
        if (!ssdpScan && discoveryMode is not DlnaPluginFactory.DiscoveryModeStaticOnly)
            configurationError =
                $"Discovery mode '{discoveryMode}' is not one of {DlnaPluginFactory.DiscoveryModeBoth}, {DlnaPluginFactory.DiscoveryModeStaticOnly}.";
        scanIntervalMinutes = Math.Clamp(
            config.TryGetValue("ScanIntervalMinutes", out var si) && int.TryParse(si, out var s) ? s : 5, 1, 1440);
        pollIntervalSeconds = Math.Clamp(
            config.TryGetValue("PollIntervalSeconds", out var pi) && int.TryParse(pi, out var p) ? p : 10, 1, 3600);
        staticRenderers = (config.GetValueOrDefault("StaticRenderers") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).Select(url => new StaticRenderer(url)).ToList();
    }

    public bool SupportsTypedCommands => true;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (configurationError is not null)
        {
            logger.LogWarning("[dlna:{Id}] {Error} The plugin does not start.", instanceId, configurationError);
            return Task.CompletedTask;
        }

        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = cts.Token;

        http = egress?.CreateHttpClient(new PluginHttpClientOptions { Timeout = HttpTimeout });
        if (http is null)
        {
            logger.LogWarning("[dlna:{Id}] no http.outbound egress granted; the plugin cannot reach renderers.", instanceId);
            return Task.CompletedTask;
        }
        soap = new DlnaSoapInvoker(http, HostGuard);

        var discovery = new DlnaDiscoveryService(host, http, SsdpSearch, HostGuard);
        discovery.OnRendererDiscovered += (desc, vmax) => SafeConnectAsync(desc, vmax);

        discoveryLoop = Task.Run(() => RunDiscoveryLoopAsync(discovery, token), token);
        return Task.CompletedTask;
    }

    private async Task RunDiscoveryLoopAsync(DlnaDiscoveryService discovery, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await DropSilentRenderersAsync();
                await Task.WhenAll(staticRenderers.Select(r => ConnectStaticAsync(discovery, r, token)).Append(ScanAsync(discovery, token)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                logger.LogError(ex, "[dlna:{Id}] discovery loop error", instanceId);
            }
            try { await Task.Delay(TimeSpan.FromMinutes(scanIntervalMinutes), Clock, token); }
            catch (OperationCanceledException) { }
        }
    }

    private async Task ScanAsync(DlnaDiscoveryService discovery, CancellationToken token)
    {
        if (!ssdpScan) return;
        await discovery.DiscoverAsync(token);
        lastSsdpScanAt = DateTimeOffset.UtcNow;
    }

    private async Task ConnectStaticAsync(DlnaDiscoveryService discovery, StaticRenderer configured, CancellationToken token)
    {
        var known = configured.Described;
        if (known is not null && renderers.TryGetValue(known.Udn, out var polled) && (polled.Online || polled.Description != known)) return;

        var resolved = await discovery.ResolveAsync(configured.Url, token, configured.Failed ? LogLevel.Debug : LogLevel.Warning);
        configured.Failed = resolved is null;
        if (resolved is null) return;

        configured.Described = resolved.Desc;
        var foundElsewhere = renderers.TryGetValue(resolved.Desc.Udn, out var other) && other.Description != known;
        if (!foundElsewhere) await SafeConnectAsync(resolved.Desc, resolved.VolumeMax);
    }

    private async Task DropSilentRenderersAsync()
    {
        foreach (var (udn, renderer) in renderers)
        {
            if (renderer.Online || renderer.SilentFor < SilenceBeforeDrop) continue;
            if (!renderers.TryRemove(KeyValuePair.Create(udn, renderer))) continue;
            LogRendererDropped(logger, instanceId, udn, SilenceBeforeDrop.TotalHours);
            await renderer.DisposeAsync();
        }
    }

    private sealed class StaticRenderer(string url)
    {
        public string Url => url;
        public RendererDescription? Described { get; set; }
        public bool Failed { get; set; }
    }

    public async Task ConnectToDeviceAsync(RendererDescription desc, int? volumeMax)
    {
        if (renderers.TryGetValue(desc.Udn, out var existing))
        {
            if (existing.Description == desc) return;
            if (!renderers.TryRemove(KeyValuePair.Create(desc.Udn, existing))) return;
            LogRendererMoved(logger, instanceId, desc.Udn, existing.Description.AvTransportControlUrl, desc.AvTransportControlUrl);
            await existing.DisposeAsync();
        }
        if (soap is null)
        {
            logger.LogWarning("[dlna:{Id}] cannot connect {Udn}: no egress client (StartAsync not run / no http.outbound).", instanceId, desc.Udn);
            return;
        }

        var target = new ResolvedRenderer(desc, volumeMax);
        if (leaseRetry.TryUpdate(desc.Udn, target)) return;

        var token = cts!.Token;
        var connected = false;
        try
        {
            connected = await TryConnectAsync(desc.Udn, target, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[dlna:{Id}] connecting {Udn} failed; retrying.", instanceId, desc.Udn);
        }

        if (!connected)
            leaseRetry.Schedule(desc.Udn, target, token);
    }

    private async Task<bool> TryConnectAsync(string udn, ResolvedRenderer target, CancellationToken ct)
    {
        if (renderers.ContainsKey(udn)) return true;
        if (soap is null) return true;

        var (desc, volumeMax) = target;
        IPluginConnectionLease? lease = null;
        if (ownership is not null)
        {
            lease = await ownership.TryAcquireAsync(udn, ct);
            if (lease is null)
            {
                LogNoLease(logger, instanceId, udn);
                return false;
            }
        }

        var renderer = new DlnaRenderer(desc, soap, host, lease, logger, volumeMax, Clock,
            onLeaseLost: lost => EvictAsync(lost, target)) { FenceInterval = OwnershipFenceInterval };

        if (renderers.TryAdd(udn, renderer))
            _ = renderer.StartAsync(TimeSpan.FromSeconds(pollIntervalSeconds), ct);
        else
            await renderer.DisposeAsync();

        return true;
    }

    private async Task EvictAsync(DlnaRenderer renderer, ResolvedRenderer target)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        evictions.TryAdd(done.Task, 0);
        var evicted = false;
        try
        {
            if (renderers.TryRemove(KeyValuePair.Create(renderer.SourceId, renderer)))
            {
                await renderer.DisposeAsync();
                evicted = true;
            }
        }
        finally
        {
            done.TrySetResult();
            evictions.TryRemove(done.Task, out _);
        }

        if (evicted && cts is { IsCancellationRequested: false })
            leaseRetry.Schedule(renderer.SourceId, target, cts.Token);
    }

    private async Task SafeConnectAsync(RendererDescription desc, int? volumeMax)
    {
        try { await ConnectToDeviceAsync(desc, volumeMax); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogError(ex, "[dlna:{Id}] connect failed for {Udn}", instanceId, desc.Udn); }
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (renderers.TryGetValue(deviceSourceId, out var r))
            await r.SendTypedCommandAsync(command, cancellationToken);
        else if (ownership is not null)
            await SendToHolderAsync(ownership, deviceSourceId, command, cancellationToken);
        else
        {
            logger.LogWarning("[dlna:{Id}] renderer {Src} not connected on this replica; command rejected.", instanceId, deviceSourceId);
            throw new InvalidOperationException($"DLNA renderer '{deviceSourceId}' is not connected on this replica.");
        }
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(
            "DLNA is a driver-model plugin. Use the typed canonical command path (SendDeviceCommandAsync with DeviceCommand).");

    private static Task SendToHolderAsync(
        IPluginConnectionOwnership ownership, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
        HolderCommand.SendAsync(
            ct => ownership.SendDeviceCommandToHolderAsync(deviceSourceId, deviceSourceId, command, ct),
            $"DLNA renderer '{deviceSourceId}'", "the command", cancellationToken);

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        foreach (var r in renderers.Values)
            await r.PollOnceAsync(cancellationToken);
    }

    public PluginHealthReport GetHealth()
    {
        if (configurationError is not null)
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, configurationError, DateTimeOffset.UtcNow);
        if (egress is null)
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, "No http.outbound egress granted", DateTimeOffset.UtcNow);
        var online = renderers.Values.Count(r => r.Online);
        var total = renderers.Count;
        return total > online
            ? new PluginHealthReport(PluginHealthStatus.Degraded, $"{online}/{total} renderers online", DateTimeOffset.UtcNow)
            : new PluginHealthReport(PluginHealthStatus.Healthy, $"{online} renderers online", DateTimeOffset.UtcNow);
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        IReadOnlyDictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["discoveredRendererCount"] = renderers.Count,
            ["onlineRendererCount"] = renderers.Values.Count(r => r.Online),
            ["lastSsdpScanAt"] = lastSsdpScanAt,
            ["renderers"] = renderers.Values.ToDictionary(
                r => r.SourceId,
                r => new Dictionary<string, object?>
                {
                    ["online"] = r.Online,
                    ["transport"] = r.LastState,
                }),
        };
        return Task.FromResult(data);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (cts is not null) await cts.CancelAsync();
        await leaseRetry.StopAsync();
        if (discoveryLoop is not null)
        {
            try { await discoveryLoop; }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            { LogDiscoveryLoopStopFailed(logger, ex, instanceId); }
        }
        foreach (var r in renderers.Values) await r.DisposeAsync();
        renderers.Clear();
        try { await Task.WhenAll(evictions.Keys); }
        catch (Exception ex) { LogEvictionStopFailed(logger, ex, instanceId); }
        http?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        cts?.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[dlna:{Id}] {Udn} moved from {OldUrl} to {Url}; reconnecting.")]
    private static partial void LogRendererMoved(ILogger logger, Guid id, string udn, string oldUrl, string url);

    [LoggerMessage(Level = LogLevel.Information, Message = "[dlna:{Id}] {Udn} has not answered for {Hours} hours; dropped until it is found again.")]
    private static partial void LogRendererDropped(ILogger logger, Guid id, string udn, double hours);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[dlna:{Id}] renderer {Udn} has no lease for this replica; not connecting.")]
    private static partial void LogNoLease(ILogger logger, Guid id, string udn);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[dlna:{Id}] discovery loop ended with error on stop")]
    private static partial void LogDiscoveryLoopStopFailed(ILogger logger, Exception exception, Guid id);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[dlna:{Id}] eviction ended with error on stop")]
    private static partial void LogEvictionStopFailed(ILogger logger, Exception exception, Guid id);
}
