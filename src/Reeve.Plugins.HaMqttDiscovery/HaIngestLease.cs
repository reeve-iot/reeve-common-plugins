using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed partial class HaIngestLease(
    Guid instanceId,
    HaMqttDiscoverySettings settings,
    IPluginConnectionOwnership? ownership,
    ILogger logger,
    Func<CancellationToken, Task> openConnectionAsync,
    Func<Task> closeConnectionAsync)
{
    private const string IngestResourceId = "mqtt-ingest";

    private volatile bool _holdsLease;
    private volatile PluginHealthReport? _standbyHealth;
    private bool _leaseLossLogged;
    private CancellationTokenSource? _ownershipCts;
    private Task? _ownershipLoop;

    public TimeSpan OwnershipInterval { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan LeaseProbeInterval { get; set; } = TimeSpan.FromSeconds(5);

    public bool IsShared => ownership is not null;

    public bool IsFollower => ownership is not null && !_holdsLease;

    public PluginHealthReport? StandbyHealth => _standbyHealth;

    public void Released() => _holdsLease = false;

    public Task TriggerResyncOnHolderAsync(CancellationToken cancellationToken) =>
        ownership!.TriggerResyncOnHolderAsync(IngestResourceId, cancellationToken);

    public Task SendDeviceCommandToHolderAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        ownership!.SendDeviceCommandToHolderAsync(IngestResourceId, deviceSourceId, commandName, payloadJson, cancellationToken);

    public Task SendDeviceCommandToHolderAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
        ownership!.SendDeviceCommandToHolderAsync(IngestResourceId, deviceSourceId, command, cancellationToken);

    public void Start()
    {
        _ownershipCts = new CancellationTokenSource();
        var token = _ownershipCts.Token;
        _ownershipLoop = Task.Run(() => OwnConnectionAsync(token), CancellationToken.None);
    }

    public async Task StopAsync()
    {
        if (_ownershipCts is null) return;
        await _ownershipCts.CancelAsync();
        if (_ownershipLoop is not null) await HaShutdown.AwaitAsync(_ownershipLoop, "connection ownership", logger, instanceId);
        _ownershipCts.Dispose();
        _ownershipCts = null;
        _ownershipLoop = null;
    }

    private async Task OwnConnectionAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var pause = OwnershipInterval;
            try
            {
                var lease = await TryAcquireIngestLeaseAsync(cancellationToken);
                if (lease is not null)
                {
                    await using (lease)
                    {
                        _holdsLease = true;
                        _standbyHealth = null;
                        if (await HoldConnectionAsync(lease, cancellationToken))
                            pause = TimeSpan.Zero;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[HaDiscovery:{Id}] The ingest lease loop failed; it releases what it holds and retries.", instanceId);
                _standbyHealth = Standby(PluginHealthStatus.Degraded, $"The ingest lease loop failed ({ex.GetType().Name}); retrying.");
            }
            finally
            {
                _holdsLease = false;
            }

            if (pause <= TimeSpan.Zero) continue;
            try
            {
                await Task.Delay(pause, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<IPluginConnectionLease?> TryAcquireIngestLeaseAsync(CancellationToken cancellationToken)
    {
        IPluginConnectionLease? lease;
        try
        {
            lease = await ownership!.TryAcquireAsync(IngestResourceId, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[HaDiscovery:{Id}] The MQTT ingest lease could not be acquired; retrying.", instanceId);
            _standbyHealth = Standby(PluginHealthStatus.Degraded, $"The ingest lease could not be checked ({ex.GetType().Name}); retrying.");
            return null;
        }

        if (lease is null)
            _standbyHealth = Standby(PluginHealthStatus.Healthy, "Standby: this replica does not hold the ingest lease and holds no broker connection.");
        return lease;
    }

    private async Task<bool> HoldConnectionAsync(IPluginConnectionLease lease, CancellationToken cancellationToken)
    {
        using var tenure = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Lost);
        try
        {
            if (!await TryOpenConnectionAsync(tenure.Token))
                return false;

            LogHoldsIngestLease(logger, instanceId, settings.Host, settings.Port);
            await ProbeUntilLostAsync(lease, tenure.Token);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogLeaseLost(null);
            return true;
        }
        finally
        {
            await closeConnectionAsync();
        }
    }

    private async Task<bool> TryOpenConnectionAsync(CancellationToken tenure)
    {
        try
        {
            await openConnectionAsync(tenure);
            return true;
        }
        catch (HaMqttDiscoveryPlugin.ChannelMapUnreadableException ex)
        {
            logger.LogWarning(ex, "[HaDiscovery:{Id}] The saved channel-number map could not be read; this replica does not ingest without it, releases the ingest lease and takes it again later.", instanceId);
            _standbyHealth = Standby(PluginHealthStatus.Unhealthy, ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "[HaDiscovery:{Id}] The broker connection could not be opened; the ingest lease is released and taken again later.", instanceId);
            _standbyHealth = Standby(PluginHealthStatus.Unhealthy, $"Could not connect to the MQTT broker {settings.Host}:{settings.Port}: {ex.Message}");
            return false;
        }
    }

    private async Task ProbeUntilLostAsync(IPluginConnectionLease lease, CancellationToken tenure)
    {
        while (true)
        {
            await Task.Delay(LeaseProbeInterval, tenure);

            bool stillOwned;
            Exception? probeFailure = null;
            try
            {
                stillOwned = await lease.IsStillOwnedAsync(tenure);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                probeFailure = ex;
                stillOwned = false;
            }

            if (!stillOwned)
            {
                LogLeaseLost(probeFailure);
                return;
            }

            _leaseLossLogged = false;
        }
    }

    private void LogLeaseLost(Exception? probeFailure)
    {
        _standbyHealth = Standby(PluginHealthStatus.Healthy, "Standby: this replica lost the ingest lease and holds no broker connection.");
        var level = _leaseLossLogged ? LogLevel.Debug : LogLevel.Warning;
        if (probeFailure is not null)
            LogLeaseProbeFailed(logger, level, probeFailure, instanceId);
        LogLeaseLostNotice(logger, level, instanceId);
        _leaseLossLogged = true;
    }

    private static PluginHealthReport Standby(PluginHealthStatus status, string message) =>
        new(status, message, DateTimeOffset.UtcNow);

    [LoggerMessage(Level = LogLevel.Information, Message = "[HaDiscovery:{Id}] This replica holds the MQTT ingest lease and connects to {Host}:{Port}.")]
    private static partial void LogHoldsIngestLease(ILogger logger, Guid id, string host, int port);

    [LoggerMessage(Message = "[HaDiscovery:{Id}] The MQTT ingest lease probe failed; treating the lease as lost.")]
    private static partial void LogLeaseProbeFailed(ILogger logger, LogLevel level, Exception exception, Guid id);

    [LoggerMessage(Message = "[HaDiscovery:{Id}] The MQTT ingest lease was lost; this replica closes its broker connection.")]
    private static partial void LogLeaseLostNotice(ILogger logger, LogLevel level, Guid id);
}
