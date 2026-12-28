using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.Cast;

internal sealed partial class CastPlugin : IInputPlugin, IPluginDiagnostics
{
    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;

    private readonly bool mdnsEnabled;
    private readonly int mdnsIntervalMinutes;
    private readonly int heartbeatSeconds;
    private readonly IReadOnlyList<(string Host, int Port)> staticDevices;
    private readonly IReadOnlySet<string> staticIds;
    private readonly bool allowUnverifiedDevices;

    private readonly CastDiscoveryService discovery;
    private readonly ConcurrentDictionary<string, CastDeviceConnection> connections = new();
    private readonly ConcurrentDictionary<string, CastDeviceIdentity> identities = new();
    private readonly ConnectionLeaseRetry<CastEndpoint> leaseRetry;

    private CancellationTokenSource? cts;
    private Task? discoveryLoop;

    internal TimeSpan OwnershipFenceInterval { get; set; } = TimeSpan.FromSeconds(30);

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal CastDeviceAuthenticator DeviceAuthenticator { get; init; } = CastDeviceAuthenticator.Google;

    internal TimeSpan LeaseRetryInterval
    {
        get => leaseRetry.Interval;
        set => leaseRetry.Interval = value;
    }

    public CastPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.host = host;
        this.logger = host.Logger;
        this.ownership = host.TryGet<IPluginConnectionOwnership>();
        leaseRetry = new ConnectionLeaseRetry<CastEndpoint>(TryConnectAsync, logger, $"Cast:{instanceId}");

        mdnsEnabled = !config.TryGetValue("MdnsEnabled", out var me) || !bool.TryParse(me, out var meParsed) || meParsed;
        mdnsIntervalMinutes = Math.Clamp(
            config.TryGetValue("MdnsScanIntervalMinutes", out var mi) && int.TryParse(mi, out var v) ? v : 5,
            1, 1440);
        heartbeatSeconds = Math.Clamp(
            config.TryGetValue("HeartbeatSeconds", out var hs) && int.TryParse(hs, out var h) ? h : 5,
            1, 600);
        staticDevices = ParseStatic(config.GetValueOrDefault("StaticDevices"));
        staticIds = staticDevices.Select(d => StaticId(d.Host, d.Port)).ToHashSet(StringComparer.Ordinal);
        allowUnverifiedDevices = config.TryGetValue("AllowUnverifiedDevices", out var au)
            && bool.TryParse(au, out var auParsed) && auParsed;

        discovery = new CastDiscoveryService(host);
        discovery.OnDeviceDiscovered += (sourceId, h, p, fn) => SafeConnectAsync(sourceId, h, p, fn);
    }

    public bool SupportsTypedCommands => true;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = cts.Token;

        if (allowUnverifiedDevices)
            logger.LogWarning(
                "[Cast:{Id}] AllowUnverifiedDevices is on: receivers that fail Cast device authentication are accepted.",
                instanceId);

        foreach (var (h, p) in staticDevices)
            _ = SafeConnectAsync(StaticId(h, p), h, p, h);

        if (mdnsEnabled)
        {
            discoveryLoop = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await discovery.DiscoverAsync(token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "[Cast:{Id}] Discovery loop error", instanceId);
                    }

                    try { await Task.Delay(TimeSpan.FromMinutes(mdnsIntervalMinutes), token); }
                    catch (OperationCanceledException) { }
                }
            }, token);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (cts is not null) await cts.CancelAsync();
        await leaseRetry.StopAsync();

        if (discoveryLoop is not null)
        {
            try { await discoveryLoop; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogDiscoveryLoopErrorOnStop(logger, ex, instanceId);
            }
        }

        foreach (var conn in connections.Values) await conn.DisposeAsync();
        connections.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        cts?.Dispose();
    }

    public async Task ConnectToDeviceAsync(string sourceId, string deviceHost, int port, string friendlyName)
    {
        if (connections.TryGetValue(sourceId, out var existing))
        {
            if (existing.Address == (deviceHost, port))
            {
                IdentityOf(sourceId)?.ReportedByDiscovery();
                return;
            }

            if (!connections.TryRemove(KeyValuePair.Create(sourceId, existing))) return;
            LogDeviceMoved(logger, instanceId, sourceId, existing.Address.Host, existing.Address.Port, deviceHost, port);
            await existing.DisposeAsync();
        }

        identities.TryRemove(sourceId, out _);
        var endpoint = new CastEndpoint(deviceHost, port, friendlyName);
        if (leaseRetry.TryUpdate(sourceId, endpoint)) return;

        var token = cts?.Token ?? default;
        var connected = false;
        try
        {
            connected = await TryConnectAsync(sourceId, endpoint, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[Cast:{Id}] Connecting {SourceId} failed; retrying.", instanceId, sourceId);
        }

        if (!connected && cts is not null)
            leaseRetry.Schedule(sourceId, endpoint, token);
    }

    private CastDeviceIdentity? IdentityOf(string sourceId) =>
        staticIds.Contains(sourceId) ? null : identities.GetOrAdd(sourceId, _ => new CastDeviceIdentity());

    private async Task<bool> TryConnectAsync(string sourceId, CastEndpoint endpoint, CancellationToken ct)
    {
        if (connections.ContainsKey(sourceId)) return true;

        IPluginConnectionLease? lease = null;
        if (ownership is not null)
        {
            lease = await ownership.TryAcquireAsync(sourceId, ct);
            if (lease is null)
            {
                LogNoLease(logger, instanceId, sourceId);
                return false;
            }
        }

        var conn = new CastDeviceConnection(
            sourceId, endpoint.FriendlyName, endpoint.Host, endpoint.Port, heartbeatSeconds,
            host, lease, logger,
            onLeaseLost: () => EvictAsync(sourceId, endpoint),
            DeviceAuthenticator,
            allowUnverifiedDevices,
            IdentityOf(sourceId),
            Clock);

        conn.FenceInterval = OwnershipFenceInterval;

        if (connections.TryAdd(sourceId, conn))
        {
            await conn.StartAsync(ct);
        }
        else
        {
            await conn.DisposeAsync();
        }

        return true;
    }

    private async Task EvictAsync(string sourceId, CastEndpoint endpoint)
    {
        if (connections.TryRemove(sourceId, out var conn))
        {
            await conn.DisposeAsync();
            if (cts is { IsCancellationRequested: false })
                leaseRetry.Schedule(sourceId, endpoint, cts.Token);
        }
    }

    private readonly record struct CastEndpoint(string Host, int Port, string FriendlyName);

    public async Task SendDeviceCommandAsync(
        string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (connections.TryGetValue(deviceSourceId, out var conn))
        {
            await conn.SendTypedCommandAsync(command, cancellationToken);
        }
        else if (ownership is not null)
        {
            await SendToHolderAsync(ownership, deviceSourceId, command, cancellationToken);
        }
        else
        {
            logger.LogWarning(
                "[Cast:{Id}] Device {SourceId} not connected on this replica; command rejected.",
                instanceId, deviceSourceId);
            throw new InvalidOperationException(
                $"Cast device '{deviceSourceId}' is not connected on this replica.");
        }
    }

    public Task SendDeviceCommandAsync(
        string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(
            "Cast is a driver-model plugin. Use the typed canonical command path " +
            "(SendDeviceCommandAsync with DeviceCommand).");

    private static Task SendToHolderAsync(
        IPluginConnectionOwnership ownership, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
        HolderCommand.SendAsync(
            ct => ownership.SendDeviceCommandToHolderAsync(deviceSourceId, deviceSourceId, command, ct),
            $"the connection to Cast device '{deviceSourceId}'", "the command", cancellationToken);

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        foreach (var conn in connections.Values)
        {
            try { await conn.RequestStatusAsync(cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "[Cast:{Id}] RequestStatusAsync failed for {SourceId}",
                    instanceId, conn.SourceId);
            }
        }
    }

    public PluginHealthReport GetHealth()
    {
        var connectedCount = connections.Values.Count(c => c.IsConnected);
        var totalCount = connections.Count;
        var degraded = totalCount > connectedCount;

        return degraded
            ? new PluginHealthReport(
                PluginHealthStatus.Degraded,
                $"{connectedCount}/{totalCount} Cast devices connected",
                DateTimeOffset.UtcNow)
            : new PluginHealthReport(
                PluginHealthStatus.Healthy,
                $"{connectedCount} Cast devices connected",
                DateTimeOffset.UtcNow);
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        IReadOnlyDictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["discoveredDeviceCount"] = (object?)connections.Count,
            ["ownedDeviceCount"] = (object?)connections.Values.Count(c => c.IsOwned),
            ["connectedDeviceIds"] = (object?)connections.Values
                .Where(c => c.IsConnected)
                .Select(c => c.SourceId)
                .ToArray(),
            ["devices"] = (object?)connections.Values.ToDictionary(
                c => c.SourceId,
                c => (object?)new Dictionary<string, object?>
                {
                    ["state"] = c.LastState,
                    ["activeApp"] = c.ActiveApp,
                    ["connected"] = c.IsConnected,
                }),
        };
        return Task.FromResult(data);
    }

    private async Task SafeConnectAsync(string sourceId, string host, int port, string friendlyName)
    {
        try { await ConnectToDeviceAsync(sourceId, host, port, friendlyName); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "[Cast:{InstanceId}] Failed to connect static device {SourceId}",
                instanceId, sourceId);
        }
    }

    private static string StaticId(string deviceHost, int port) => $"{deviceHost}:{port}";

    private static IReadOnlyList<(string, int)> ParseStatic(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return Array.Empty<(string, int)>();

        var list = new List<(string, int)>();
        foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var hp = part.Split(':', 2);
            list.Add((hp[0], hp.Length > 1 && int.TryParse(hp[1], out var p) ? p : 8009));
        }
        return list;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Cast:{Id}] Discovery loop completed with error on stop")]
    private static partial void LogDiscoveryLoopErrorOnStop(ILogger logger, Exception ex, Guid id);

    [LoggerMessage(Level = LogLevel.Information, Message = "[Cast:{Id}] {SourceId} moved from {OldHost}:{OldPort} to {Host}:{Port}; reconnecting.")]
    private static partial void LogDeviceMoved(ILogger logger, Guid id, string sourceId, string oldHost, int oldPort, string host, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Cast:{Id}] Device {SourceId} has no lease for this replica; not connecting.")]
    private static partial void LogNoLease(ILogger logger, Guid id, string sourceId);
}
