using System.Net;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.MideaAc.Canonical;
using Reeve.Plugins.MideaAc.Cloud;
using Reeve.Plugins.MideaAc.Credentials;
using Reeve.Plugins.MideaAc.Device;
using Reeve.Plugins.MideaAc.Discovery;
using Reeve.Plugins.MideaAc.Protocol;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.MideaAc;

public sealed partial class MideaAcPlugin : IInputPlugin
{
    private readonly Guid instanceId;
    private readonly IPluginHostServices hostServices;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;

    private readonly MideaAcConfig? config;
    private readonly string? configError;

    private readonly SemaphoreSlim deviceLock = new(1, 1);
    private int failedAttempts;

    private MideaCredentialSource? credentials;

    private CancellationTokenSource? lifetimeCts;
    private Task? workerTask;
    private Action<AssemblyLoadContext>? unloadHandler;

    private IPluginConnectionLease? lease;
    private MideaConnection? connection;
    private MideaAcDevice? device;

    private MideaAcCapabilities? capabilities;
    private string? lastCapabilityFingerprint;
    private MideaAcState? lastState;
    private DateTimeOffset? lastSuccessfulPoll;
    private string? lastError;
    private volatile bool started;
    private volatile bool isLeader;
    private bool reportedUnavailable;

    public MideaAcPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
    {
        this.instanceId = instanceId;
        this.hostServices = hostServices ?? throw new ArgumentNullException(nameof(hostServices));
        this.logger = hostServices.Logger;

        this.ownership = hostServices.TryGet<IPluginConnectionOwnership>();

        try
        {
            this.config = MideaAcConfig.Parse(config, this.logger, instanceId);
        }
        catch (ArgumentException ex)
        {
            this.configError = ex.Message;
            this.config = null;
        }
    }

    internal MideaCredentialSource Credentials =>
        credentials ??= CredentialSourceFactory?.Invoke() ?? BuildCredentialSource();

    internal Func<MideaCredentialSource>? CredentialSourceFactory { get; set; }

    private MideaCredentialSource BuildCredentialSource()
    {
        var storage = hostServices.TryGet<IObjectStorageAccess>()?.Storage;
        var store = new MideaCredentialStore(storage, logger);

        var discoveryClient = new MideaDiscoveryClient(
            () => new MideaUdpDatagramTransport(config!.DeviceIp, MideaDiscoveryProtocol.DiscoveryPort),
            logger);

        return new MideaCredentialSource(
            config!,
            store,
            BuildCloudClient,
            discoveryClient,
            ownership,
            logger)
        {
            DeviceValidator = AcceptedByDeviceAsync,
        };
    }

    private async Task<bool> AcceptedByDeviceAsync(MideaCredentials candidate, CancellationToken cancellationToken)
    {
        await using var transport = TransportFactory(config!);
        await using var probe = new MideaConnection(
            transport,
            new MideaConnectionOptions
            {
                DeviceId = candidate.DeviceId,
                Token = Convert.FromHexString(candidate.Token),
                Key = Convert.FromHexString(candidate.Key),
                HandshakeSettleDelay = HandshakeSettleDelay,
            },
            logger);

        await probe.OpenAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private IMideaCloudClient? BuildCloudClient()
    {
        var egress = hostServices.TryGet<IHttpEgress>();
        if (egress is null)
        {
            return null;
        }

        var http = egress.CreateHttpClient(new PluginHttpClientOptions { Timeout = TimeSpan.FromSeconds(20) });

        return new MideaNetHomePlusCloud(
            http,
            config!.MideaRegion,
            config.MideaAccount,
            config.MideaPassword,
            logger);
    }

    public bool SupportsTypedCommands => true;

    internal MideaAcConfig? Config => config;

    internal string? ConfigError => configError;

    internal bool IsLeader => isLeader;

    internal MideaAcState? LastState => lastState;

    internal MideaAcCapabilities? Capabilities => capabilities;

    internal TimeSpan FollowerRetryInterval { get; set; } = TimeSpan.FromSeconds(45);

    internal Func<MideaAcConfig, IMideaTransport> TransportFactory { get; set; } =
        cfg => new MideaTcpTransport(cfg.DeviceIp, cfg.Port, TimeSpan.FromSeconds(10));

    internal TimeSpan HandshakeSettleDelay { get; set; } = TimeSpan.FromSeconds(1);

    internal TimeSpan? PollIntervalOverride { get; set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (config is null)
        {
            LogNotConfigured(logger, instanceId, configError);
            return Task.CompletedTask;
        }

        LogStarting(logger, instanceId, config);

        lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        started = true;

        var context = AssemblyLoadContext.GetLoadContext(typeof(MideaAcPlugin).Assembly);
        if (context is not null)
        {
            unloadHandler = _ => lifetimeCts?.Cancel();
            context.Unloading += unloadHandler;
        }

        workerTask = Task.Run(() => RunAsync(lifetimeCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        started = false;

        if (lifetimeCts is not null)
        {
            await lifetimeCts.CancelAsync().ConfigureAwait(false);
        }

        if (workerTask is not null)
        {
            try
            {
                await workerTask.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                logger.LogWarning("The Midea AC plugin worker did not finish within the timeout; releasing resources anyway.");
            }

            workerTask = null;
        }

        await TeardownAsync().ConfigureAwait(false);
    }

    public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "The Midea AC plugin accepts typed canonical commands only. The vendor properties (midea.*) are read-only.");

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (config is null)
        {
            throw new InvalidOperationException(
                "The plugin is not configured yet: set the air conditioner's IP address first.");
        }

        if (ownership is not null && !isLeader)
        {
            await SendToHolderAsync(deviceSourceId, command, cancellationToken).ConfigureAwait(false);
            return;
        }

        await deviceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ExecuteCommandLockedAsync(command, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            deviceLock.Release();
        }
    }

    private Task SendToHolderAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
        HolderCommand.SendAsync(
            ct => ownership!.SendDeviceCommandToHolderAsync(config!.DeviceIp.ToString(), deviceSourceId, command, ct),
            "the air conditioner connection", "the command", cancellationToken);

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;

        if (config is null)
        {
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, configError, now);
        }

        if (!started)
        {
            return new PluginHealthReport(PluginHealthStatus.Unknown, "Not started.", now);
        }

        if (!isLeader)
        {
            return new PluginHealthReport(PluginHealthStatus.Healthy,
                "follower — another replica holds the device connection", now);
        }

        if (lastSuccessfulPoll is null)
        {
            return new PluginHealthReport(PluginHealthStatus.Degraded,
                credentials?.LastFailure ?? lastError ?? "Leader, but no successful read yet.", now);
        }

        var age = now - lastSuccessfulPoll.Value;
        if (age > config.PollInterval * 3)
        {
            return new PluginHealthReport(PluginHealthStatus.Degraded,
                $"Last successful read {age.TotalSeconds:0} s ago. {lastError}", now);
        }

        return new PluginHealthReport(PluginHealthStatus.Healthy, null, now);
    }

    public async ValueTask DisposeAsync()
    {
        started = false;

        if (lifetimeCts is not null)
        {
            await lifetimeCts.CancelAsync().ConfigureAwait(false);
        }

        await TeardownAsync().ConfigureAwait(false);
        lifetimeCts?.Dispose();
        lifetimeCts = null;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        failedAttempts = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!await TryPromoteToLeaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    await DelayAsync(Jitter(FollowerRetryInterval), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await LeaderLoopAsync(cancellationToken).ConfigureAwait(false);
                failedAttempts = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (MideaAuthenticationException ex)
            {
                logger.LogError(ex, "The air conditioner rejected the handshake — attempting one credential renewal.");
                await ReportUnavailableIfLeaderAsync(cancellationToken).ConfigureAwait(false);
                await ReleaseConnectionExclusiveAsync().ConfigureAwait(false);

                try
                {
                    await Credentials.RenewAfterDeviceRejectionAsync(cancellationToken).ConfigureAwait(false);
                    lastError = null;

                    continue;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception renewal) when (renewal is not OperationCanceledException)
                {
                    lastError = renewal.Message;
                    logger.LogError(
                        "Credential renewal failed: {Reason} The plugin stays Degraded.",
                        renewal.Message);
                    await DelayAsync(TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                failedAttempts++;
                var delay = MideaBackoff.NextDelay(failedAttempts);
                logger.LogWarning(ex,
                    "The air conditioner connection dropped (attempt {Attempt}); retrying in {Delay}.", failedAttempts, delay);

                await ReportUnavailableIfLeaderAsync(cancellationToken).ConfigureAwait(false);
                await ReleaseConnectionExclusiveAsync().ConfigureAwait(false);
                await DelayAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        await TeardownAsync().ConfigureAwait(false);
    }

    private async Task LeaderLoopAsync(CancellationToken cancellationToken)
    {
        await deviceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            deviceLock.Release();
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            if (!await StillOwnsLeaseAsync(cancellationToken).ConfigureAwait(false))
            {
                logger.LogWarning("Lost the connection lease; closing the connection so a peer can take over.");
                await ReleaseConnectionExclusiveAsync().ConfigureAwait(false);
                return;
            }

            await deviceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var state = await WithIdleReconnectAsync((d, ct) => d.QueryStateAsync(ct), cancellationToken)
                    .ConfigureAwait(false);
                await PublishStateAsync(state, cancellationToken).ConfigureAwait(false);
                failedAttempts = 0;
            }
            finally
            {
                deviceLock.Release();
            }

            await DelayAsync(PollIntervalOverride ?? config!.PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<T> WithIdleReconnectAsync<T>(
        Func<MideaAcDevice, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            return await operation(device!, cancellationToken).ConfigureAwait(false);
        }
        catch (MideaProtocolException ex)
        {
            await DisposeConnectionAsync().ConfigureAwait(false);

            if (lastSuccessfulPoll is null || cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            logger.LogDebug(ex,
                "The air conditioner closed the idle connection; reconnecting once before retrying.");

            await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                return await operation(device!, cancellationToken).ConfigureAwait(false);
            }
            catch (MideaProtocolException)
            {
                await DisposeConnectionAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private async Task<bool> TryPromoteToLeaderAsync(CancellationToken cancellationToken)
    {
        if (isLeader)
        {
            return true;
        }

        if (ownership is null)
        {
            isLeader = true;
            return true;
        }

        lease = await ownership.TryAcquireAsync(config!.DeviceIp.ToString(), cancellationToken).ConfigureAwait(false);

        if (lease is null)
        {
            isLeader = false;
            return false;
        }

        isLeader = true;
        return true;
    }

    private async Task<bool> StillOwnsLeaseAsync(CancellationToken cancellationToken)
    {
        if (lease is null)
        {
            return true;
        }

        try
        {
            return await lease.IsStillOwnedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The lease probe threw; treating that as a lost lease.");
            return false;
        }
    }

    private async Task OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var transport = TransportFactory(config!);

        var deviceCredentials = await Credentials.GetAsync(cancellationToken).ConfigureAwait(false);

        var options = new MideaConnectionOptions
        {
            DeviceId = deviceCredentials.DeviceId,
            Token = Convert.FromHexString(deviceCredentials.Token),
            Key = Convert.FromHexString(deviceCredentials.Key),
            HandshakeSettleDelay = HandshakeSettleDelay,
        };

        var opened = new MideaConnection(transport, options, logger);
        await opened.OpenAsync(cancellationToken).ConfigureAwait(false);

        connection = opened;
        device = new MideaAcDevice(opened, logger);

        capabilities = await device.QueryCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        lastError = null;

        var fingerprint = capabilities.Fingerprint;

        if (lastCapabilityFingerprint is null || lastCapabilityFingerprint != fingerprint)
        {
            var descriptor = MideaCanonicalMapper.BuildDescriptor(SourceId, config!.FriendlyName, capabilities, lastState);
            await hostServices.DeviceEvents.DeviceDiscoveredAsync(descriptor, cancellationToken).ConfigureAwait(false);

            if (lastCapabilityFingerprint is null)
            {
                LogConnected(logger, config.DeviceIp, capabilities);
            }
            else
            {
                LogCapabilitiesChanged(logger, config.DeviceIp, capabilities);
            }

            lastCapabilityFingerprint = fingerprint;
        }
        else
        {
            LogReconnectedUnchanged(logger, config!.DeviceIp);
        }
    }

    private async Task ReportUnavailableIfLeaderAsync(CancellationToken cancellationToken)
    {
        if (!isLeader || reportedUnavailable)
        {
            return;
        }

        try
        {
            await hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(SourceId, false, cancellationToken).ConfigureAwait(false);
            reportedUnavailable = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not report the air conditioner unavailable.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task PublishStateAsync(MideaAcState state, CancellationToken cancellationToken)
    {
        reportedUnavailable = false;
        lastState = state;
        lastSuccessfulPoll = DateTimeOffset.UtcNow;
        lastError = null;

        var canonical = MideaCanonicalMapper.BuildState(
            DeviceIdFor(SourceId), SourceId, config!.FriendlyName, state, capabilities!, online: true, lastSuccessfulPoll.Value);

        await hostServices.DeviceEvents
            .DeviceStateChangedAsync(SourceId, canonical, rawVendorPayload: null, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task ExecuteCommandLockedAsync(DeviceCommand command, CancellationToken cancellationToken)
    {
        if (device is null || capabilities is null)
        {
            throw new InvalidOperationException(
                "The air conditioner connection is not open (starting up or reconnecting after a failure); the command was not sent.");
        }

        var baseline = lastState
            ?? await WithIdleReconnectAsync((d, ct) => d.QueryStateAsync(ct), cancellationToken).ConfigureAwait(false);
        var (setpoint, unhandled) = MideaCanonicalMapper.ApplyCommand(
            MideaAcSetpoint.FromState(baseline), command, capabilities, baseline.IndoorTemperature);

        if (unhandled.Count > 0)
        {
            throw new NotSupportedException(
                $"The air conditioner does not support the capability: {string.Join(", ", unhandled)}.");
        }

        var result = await WithIdleReconnectAsync((d, ct) => d.ApplyAsync(setpoint, ct), cancellationToken)
            .ConfigureAwait(false);
        await PublishStateAsync(result, cancellationToken).ConfigureAwait(false);
    }

    private async Task DisposeConnectionAsync()
    {
        var current = Interlocked.Exchange(ref connection, null);
        device = null;

        if (current is not null)
        {
            await current.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ReleaseConnectionAsync()
    {
        await DisposeConnectionAsync().ConfigureAwait(false);

        var currentLease = Interlocked.Exchange(ref lease, null);
        if (currentLease is not null)
        {
            await currentLease.DisposeAsync().ConfigureAwait(false);
        }

        isLeader = false;
    }

    private async Task ReleaseConnectionExclusiveAsync()
    {
        await deviceLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await ReleaseConnectionAsync().ConfigureAwait(false);
        }
        finally
        {
            deviceLock.Release();
        }
    }

    private async Task TeardownAsync()
    {
        var context = AssemblyLoadContext.GetLoadContext(typeof(MideaAcPlugin).Assembly);
        if (context is not null && unloadHandler is not null)
        {
            context.Unloading -= unloadHandler;
            unloadHandler = null;
        }

        await ReleaseConnectionExclusiveAsync().ConfigureAwait(false);
    }

    internal string SourceId => $"midea-ac:{instanceId:N}";

    private static Guid DeviceIdFor(string sourceId)
    {
        var bytes = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(sourceId));
        return new Guid(bytes);
    }

    private static TimeSpan Jitter(TimeSpan interval) =>
        interval + TimeSpan.FromMilliseconds(
            System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, (int)interval.TotalMilliseconds + 1));

    private static Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, cancellationToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "Midea AC plugin instance {InstanceId} is not configured yet: {Problem} Not starting the poll loop; complete the instance configuration.")]
    private static partial void LogNotConfigured(ILogger logger, Guid instanceId, string? problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "Midea AC plugin {InstanceId} starting for {Config}.")]
    private static partial void LogStarting(ILogger logger, Guid instanceId, MideaAcConfig? config);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to the air conditioner at {Ip}. Capabilities: {Capabilities}")]
    private static partial void LogConnected(ILogger logger, IPAddress ip, MideaAcCapabilities capabilities);

    [LoggerMessage(Level = LogLevel.Information, Message = "The air conditioner's capabilities changed; re-announcing {Ip}. Capabilities: {Capabilities}")]
    private static partial void LogCapabilitiesChanged(ILogger logger, IPAddress ip, MideaAcCapabilities capabilities);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reconnected to the air conditioner at {Ip}; its capabilities are unchanged.")]
    private static partial void LogReconnectedUnchanged(ILogger logger, IPAddress ip);
}
