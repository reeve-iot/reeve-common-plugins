using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal sealed partial class Zigbee2MqttIngestLease(
    Guid instanceId,
    Zigbee2MqttSettings settings,
    ILogger logger,
    TimeProvider timeProvider,
    Func<CancellationToken, Task> openConnectionAsync,
    Func<Task> closeConnectionAsync,
    Func<CancellationToken, Task> probeHeldAsync)
{
    internal const string IngestResourceId = "mqtt-ingest";

    private IPluginConnectionOwnership? _ownership;
    private CancellationTokenSource? _lifetime;
    private Task? _leaseLoop;
    private volatile IPluginConnectionLease? _heldLease;
    private volatile PluginHealthReport? _standbyHealth;

    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan ProbeInterval { get; set; } = TimeSpan.FromSeconds(10);

    public bool IsRunning => _leaseLoop is not null;

    public bool IsHeld => _heldLease is not null;

    public PluginHealthReport? StandbyHealth => _standbyHealth;

    public async Task StartAsync(IPluginConnectionOwnership ownership, CancellationToken cancellationToken)
    {
        _ownership = ownership;
        var lifetime = new CancellationTokenSource();
        try
        {
            var lease = await TryTakeIngestLeaseAsync(cancellationToken);
            _lifetime = lifetime;
            _leaseLoop = Task.Run(() => MaintainIngestLeaseAsync(lease, lifetime.Token), CancellationToken.None);
        }
        catch
        {
            lifetime.Dispose();
            throw;
        }
    }

    public async Task StopAsync()
    {
        var lifetime = _lifetime;
        var loop = _leaseLoop;
        _lifetime = null;
        _leaseLoop = null;
        if (lifetime is null || loop is null) return;

        await lifetime.CancelAsync();
        try
        {
            await loop;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] The ingest lease loop ended with an error.", instanceId);
        }
        finally
        {
            lifetime.Dispose();
        }
    }

    private async Task<IPluginConnectionLease?> TryTakeIngestLeaseAsync(CancellationToken cancellationToken)
    {
        IPluginConnectionLease? lease;
        try
        {
            lease = await _ownership!.TryAcquireAsync(IngestResourceId, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] The MQTT ingest lease could not be acquired; retrying.", instanceId);
            _standbyHealth = Standby(PluginHealthStatus.Degraded,
                $"The ingest lease could not be checked ({ex.GetType().Name}); retrying.");
            return null;
        }

        if (lease is null)
        {
            _standbyHealth = Standby(PluginHealthStatus.Healthy,
                "Standby: this replica does not hold the ingest lease and holds no broker connection.");
            return null;
        }

        _heldLease = lease;
        _standbyHealth = null;
        try
        {
            await openConnectionAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            await ReleaseIngestAsync(lease);
            if (cancellationToken.IsCancellationRequested) throw;
            logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] The broker connection could not be opened; the ingest lease is released and taken again later.", instanceId);
            _standbyHealth = Standby(PluginHealthStatus.Unhealthy,
                $"Could not connect to the MQTT broker {settings.Host}:{settings.Port}: {ex.Message}");
            return null;
        }

        LogHoldsIngestLease(logger, instanceId, settings.Host, settings.Port);
        return lease;
    }

    private static PluginHealthReport Standby(PluginHealthStatus status, string message) =>
        new(status, message, DateTimeOffset.UtcNow);

    private async Task MaintainIngestLeaseAsync(IPluginConnectionLease? held, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                try
                {
                    if (held is null)
                    {
                        await Task.Delay(RetryInterval, timeProvider, cancellationToken);
                        held = await TryTakeIngestLeaseAsync(cancellationToken);
                        continue;
                    }

                    await HoldIngestLeaseAsync(held, cancellationToken);
                    var lost = held;
                    held = null;
                    _standbyHealth = Standby(PluginHealthStatus.Healthy,
                        "Standby: this replica lost the ingest lease and holds no broker connection.");
                    await ReleaseIngestAsync(lost);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "[Zigbee2Mqtt:{InstanceId}] The ingest lease loop failed; it releases what it holds and retries.", instanceId);
                    _standbyHealth = Standby(PluginHealthStatus.Degraded,
                        $"The ingest lease loop failed ({ex.GetType().Name}); retrying.");
                    if (held is not null)
                    {
                        var failed = held;
                        held = null;
                        await ReleaseIngestAsync(failed);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (held is not null)
            {
                await ReleaseIngestAsync(held);
            }
        }
    }

    private async Task HoldIngestLeaseAsync(IPluginConnectionLease lease, CancellationToken cancellationToken)
    {
        using var lostOrStopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Lost);
        while (true)
        {
            try
            {
                await Task.Delay(ProbeInterval, timeProvider, lostOrStopped.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("[Zigbee2Mqtt:{InstanceId}] The MQTT ingest lease was lost; this replica closes its broker connection.", instanceId);
                return;
            }

            bool owned;
            try
            {
                owned = await lease.IsStillOwnedAsync(cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] The MQTT ingest lease probe failed; treating the lease as lost.", instanceId);
                owned = false;
            }

            if (!owned)
            {
                logger.LogWarning("[Zigbee2Mqtt:{InstanceId}] The MQTT ingest lease is no longer held; this replica closes its broker connection.", instanceId);
                return;
            }

            await probeHeldAsync(cancellationToken);
        }
    }

    private async Task ReleaseIngestAsync(IPluginConnectionLease lease)
    {
        _heldLease = null;
        await closeConnectionAsync();

        try
        {
            await lease.DisposeAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Zigbee2Mqtt:{InstanceId}] The MQTT ingest lease could not be released; it expires on its own.", instanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[Zigbee2Mqtt:{InstanceId}] This replica holds the MQTT ingest lease and connects to {Host}:{Port}.")]
    private static partial void LogHoldsIngestLease(ILogger logger, Guid instanceId, string? host, int port);
}
