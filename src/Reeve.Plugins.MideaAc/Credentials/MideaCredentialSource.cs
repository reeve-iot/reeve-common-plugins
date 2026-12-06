using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.MideaAc.Cloud;
using Reeve.Plugins.MideaAc.Discovery;

namespace Reeve.Plugins.MideaAc.Credentials;

internal sealed partial class MideaCredentialSource
{
    public const string AcquisitionLeaseResourceId = "midea:cloud-credential";

    public static readonly TimeSpan MinimumTimeBetweenAcquisitions = TimeSpan.FromHours(1);

    private static readonly TimeSpan PeerAcquisitionWait = TimeSpan.FromSeconds(5);

    private readonly MideaAcConfig config;
    private readonly MideaCredentialStore store;
    private readonly Func<IMideaCloudClient?> cloudFactory;
    private readonly MideaDiscoveryClient discovery;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly ILogger logger;
    private readonly Func<DateTimeOffset> clock;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    private readonly SemaphoreSlim gate = new(1, 1);

    private MideaCredentials? current;
    private DateTimeOffset? lastAcquisitionAttempt;
    private (DateTimeOffset At, string Reason)? lastFailedProbe;
    private ulong? discoveredDeviceId;

    public MideaCredentialSource(
        MideaAcConfig config,
        MideaCredentialStore store,
        Func<IMideaCloudClient?> cloudFactory,
        MideaDiscoveryClient discovery,
        IPluginConnectionOwnership? ownership,
        ILogger logger,
        Func<DateTimeOffset>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.config = config ?? throw new ArgumentNullException(nameof(config));
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.cloudFactory = cloudFactory ?? throw new ArgumentNullException(nameof(cloudFactory));
        this.discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        this.ownership = ownership;
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.delay = delay ?? ((d, ct) => Task.Delay(d, ct));
    }

    public bool UsingManualCredentials => config.HasManualCredentials;

    public Func<MideaCredentials, CancellationToken, Task<bool>>? DeviceValidator { get; set; }

    public string? LastFailure { get; private set; }

    public async Task<MideaCredentials> GetAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (current is not null)
            {
                return current;
            }

            if (config.HasManualCredentials)
            {
                var manualDeviceId = await ResolveDeviceIdAsync(cancellationToken).ConfigureAwait(false);

                current = new MideaCredentials
                {
                    DeviceId = manualDeviceId,
                    Token = config.Token!,
                    Key = config.Key!,
                    Origin = MideaCredentialOrigin.Manual,
                };

                logger.LogInformation("Using the credentials supplied in the configuration; the Midea cloud will not be contacted.");
                return current;
            }

            var deviceId = await ResolveDeviceIdAsync(cancellationToken).ConfigureAwait(false);

            var stored = await store.TryLoadAsync(deviceId, cancellationToken).ConfigureAwait(false);
            if (stored is not null)
            {
                LogUsingStoredCredentials(logger, deviceId);
                current = stored;
                return current;
            }

            current = await AcquireAsync(deviceId, cancellationToken).ConfigureAwait(false);
            return current;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<MideaCredentials> RenewAfterDeviceRejectionAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (config.HasManualCredentials)
            {
                LastFailure =
                    "The device rejected the credentials entered manually in the configuration. " +
                    "The plugin will not overwrite them — update the token and key, or clear both fields " +
                    "to allow automatic acquisition.";
                throw new MideaCredentialException(LastFailure);
            }

            var deviceId = await ResolveDeviceIdAsync(cancellationToken).ConfigureAwait(false);

            await store.InvalidateAsync(deviceId, cancellationToken).ConfigureAwait(false);
            current = null;

            current = await AcquireAsync(deviceId, cancellationToken).ConfigureAwait(false);
            return current;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ulong> ResolveDeviceIdAsync(CancellationToken cancellationToken)
    {
        if (config.DeviceId is { } configured)
        {
            return configured;
        }

        if (discoveredDeviceId is { } remembered)
        {
            return remembered;
        }

        if (lastFailedProbe is { } failed)
        {
            var sinceProbe = clock() - failed.At;
            if (sinceProbe >= TimeSpan.Zero && sinceProbe < MinimumTimeBetweenAcquisitions)
            {
                var nextProbe = MinimumTimeBetweenAcquisitions - sinceProbe;
                LastFailure =
                    $"Discovery of the device at {config.DeviceIp} failed {sinceProbe.TotalMinutes:0} min ago: {failed.Reason} " +
                    $"The next probe is allowed in {nextProbe.TotalMinutes:0} min (the probe shares the one-per-hour limit). " +
                    "Setting deviceId in the configuration skips the probe entirely.";
                logger.LogWarning("{Reason}", LastFailure);
                throw new MideaCredentialException(LastFailure);
            }
        }

        MideaDiscoveredDevice device;
        try
        {
            device = await discovery
                .DiscoverAsync(config.DeviceIp, MideaDiscoveryClient.DefaultTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (MideaDiscoveryException ex)
        {
            lastFailedProbe = (clock(), ex.Message);
            LastFailure = ex.Message;
            throw;
        }

        lastFailedProbe = null;
        LastFailure = null;

        if (!device.IsAirConditioner)
        {
            throw new MideaCredentialException(
                $"The Midea device answering at {config.DeviceIp} is appliance type 0x{device.DeviceType:X2}, " +
                "and this plugin supports air conditioners only (0xAC).");
        }

        if (!device.IsSupportedProtocolVersion)
        {
            throw new MideaCredentialException(
                $"Device {config.DeviceIp} speaks Midea LAN V{device.ProtocolVersion}, " +
                "and this plugin supports V3 only (token + key).");
        }

        discoveredDeviceId = device.DeviceId;
        return device.DeviceId;
    }

    private async Task<MideaCredentials> AcquireAsync(ulong deviceId, CancellationToken cancellationToken)
    {
        if (lastAcquisitionAttempt is { } last)
        {
            var elapsed = clock() - last;
            if (elapsed < MinimumTimeBetweenAcquisitions)
            {
                var wait = MinimumTimeBetweenAcquisitions - elapsed;
                LastFailure =
                    $"The previous credential acquisition attempt was {elapsed.TotalMinutes:0} min ago. " +
                    $"The next one is allowed in {wait.TotalMinutes:0} min (hard limit: one attempt per hour).";
                logger.LogWarning("{Reason}", LastFailure);
                throw new MideaCredentialException(LastFailure);
            }
        }

        await using var lease = ownership is null
            ? null
            : await ownership.TryAcquireAsync(AcquisitionLeaseResourceId, cancellationToken).ConfigureAwait(false);

        if (ownership is not null && lease is null)
        {
            LogQueuedBehindPeer(deviceId);
            await delay(PeerAcquisitionWait, cancellationToken).ConfigureAwait(false);

            var peerResult = await store.TryLoadAsync(deviceId, cancellationToken).ConfigureAwait(false);
            if (peerResult is not null)
            {
                return peerResult;
            }

            LastFailure = "Another replica is fetching credentials and has not stored them yet.";
            throw new MideaCredentialException(LastFailure);
        }

        var storedNow = await store.TryLoadAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (storedNow is not null)
        {
            return storedNow;
        }

        var cloud = cloudFactory();
        if (cloud is null)
        {
            LastFailure =
                "No outbound network access (the http.outbound permission). " +
                "Grant it to this plugin instance, or enter the token and key manually in the configuration.";
            throw new MideaCredentialException(LastFailure);
        }

        lastAcquisitionAttempt = clock();

        IReadOnlyList<MideaCloudToken> candidates;
        try
        {
            candidates = await cloud.GetTokensAsync(deviceId, cancellationToken).ConfigureAwait(false);
        }
        catch (MideaCloudException ex)
        {
            LastFailure = ex.Message;
            throw new MideaCredentialException(ex.Message, ex);
        }

        var refusals = new List<string>();

        foreach (var candidate in candidates)
        {
            var credentials = new MideaCredentials
            {
                DeviceId = deviceId,
                Token = candidate.Token,
                Key = candidate.Key,
                Origin = MideaCredentialOrigin.Cloud,
            };

            if (DeviceValidator is not null
                && !await AcceptedByDeviceAsync(credentials, candidate, refusals, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            await store.SaveAsync(credentials, cancellationToken).ConfigureAwait(false);
            LastFailure = null;
            return credentials;
        }

        LastFailure =
            $"The cloud returned {candidates.Count} credential pair(s) for device {deviceId}, " +
            $"but the device refused every one of them. Details: {string.Join("; ", refusals)}.";
        throw new MideaCredentialException(LastFailure);
    }

    private async Task<bool> AcceptedByDeviceAsync(
        MideaCredentials credentials,
        MideaCloudToken candidate,
        List<string> refusals,
        CancellationToken cancellationToken)
    {
        var order = candidate.FromLittleEndianUdpid ? "little-endian" : "big-endian";

        try
        {
            if (await DeviceValidator!(credentials, cancellationToken).ConfigureAwait(false))
            {
                LogCredentialsAccepted(logger, credentials.DeviceId, order);
                return true;
            }

            refusals.Add($"{order}: the device refused the pair");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            refusals.Add($"{order}: {ex.Message}");
        }

        logger.LogWarning("Device {DeviceId} did not accept the credentials from the {Order} udpid; trying the next pair.",
            credentials.DeviceId, order);
        return false;
    }

    private void LogQueuedBehindPeer(ulong deviceId) =>
        LogWaitingForPeerFetch(logger, AcquisitionLeaseResourceId, deviceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Device {DeviceId} accepted the credentials from the {Order} udpid.")]
    private static partial void LogCredentialsAccepted(ILogger logger, ulong deviceId, string order);

    [LoggerMessage(Level = LogLevel.Information, Message = "Using stored credentials for device {DeviceId}; no cloud call.")]
    private static partial void LogUsingStoredCredentials(ILogger logger, ulong deviceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Another replica holds the {Lease} lease and is fetching credentials for device {DeviceId}; waiting, then re-checking storage.")]
    private static partial void LogWaitingForPeerFetch(ILogger logger, string lease, ulong deviceId);
}

internal sealed class MideaCredentialException(string message, Exception? innerException = null)
    : Exception(message, innerException);
