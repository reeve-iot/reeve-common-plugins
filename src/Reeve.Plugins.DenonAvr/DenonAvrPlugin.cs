using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.DenonAvr;

internal sealed partial class DenonAvrPlugin : IInputPlugin, IPluginDiagnostics
{
    internal const string LeaseResource = "receiver";
    internal const int MinPollSeconds = 2;
    internal const int MaxPollSeconds = 3600;
    internal static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(10);

    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly IHttpEgress? egress;
    private readonly DenonAvrOptions? options;
    private readonly string? configurationError;
    private readonly ConnectionLeaseRetry<DenonAvrOptions> leaseRetry;
    private readonly DenonAvrIdentity identity = new();
    private readonly SemaphoreSlim connectGate = new(1, 1);

    private volatile DenonAvrReceiver? receiver;
    private HttpClient? http;
    private CancellationTokenSource? cts;

    public DenonAvrPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.host = host;
        logger = host.Logger;
        ownership = host.TryGet<IPluginConnectionOwnership>();
        egress = host.TryGet<IHttpEgress>();
        leaseRetry = new ConnectionLeaseRetry<DenonAvrOptions>(
            (_, target, ct) => TryConnectAsync(target, ct), logger, $"denonavr:{instanceId}");
        (options, configurationError) = ReadOptions(config, logger, instanceId);
    }

    internal DenonAvrEndpoints Endpoints { get; init; } = DenonAvrEndpoints.Default;

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal TimeSpan OwnershipFenceInterval { get; init; } = TimeSpan.FromSeconds(30);

    internal TimeSpan TelnetReconnectInterval { get; init; } = TimeSpan.FromSeconds(30);

    internal TimeSpan TelnetIdleInterval { get; init; } = TimeSpan.FromSeconds(30);

    internal TimeSpan ReadingGap { get; init; } = TimeSpan.FromSeconds(1);

    internal TimeSpan ConfirmationLifetime { get; init; } = TimeSpan.FromSeconds(1);

    internal TimeSpan SoundModeRecheck { get; init; } = TimeSpan.FromMilliseconds(500);

    internal TimeSpan SoundModeWindow { get; init; } = TimeSpan.FromSeconds(3);
    internal TimeSpan PowerOnSoundModeWindow { get; init; } = TimeSpan.FromSeconds(10);

    internal TimeSpan SoundModeSettleTime { get; init; } = TimeSpan.FromSeconds(1);

    internal TimeSpan LeaseRetryInterval
    {
        get => leaseRetry.Interval;
        set => leaseRetry.Interval = value;
    }

    internal DenonAvrReceiver? Receiver => receiver;

    public bool SupportsTypedCommands => true;

    internal static (DenonAvrOptions? Options, string? Error) ReadOptions(
        IReadOnlyDictionary<string, string> config, ILogger logger, Guid instanceId)
    {
        var hostName = (config.GetValueOrDefault(DenonAvrPluginFactory.HostKey) ?? "").Trim();
        if (hostName.Length == 0)
            return (null, "The receiver address is empty. Enter the IP address or host name of the receiver.");
        if (HostProblem(hostName) is { } problem) return (null, problem);

        var flags = new Dictionary<string, bool>
        {
            [DenonAvrPluginFactory.Zone2Key] = false,
            [DenonAvrPluginFactory.Zone3Key] = false,
            [DenonAvrPluginFactory.ShowAllSourcesKey] = false,
            [DenonAvrPluginFactory.UseTelnetKey] = true,
        };
        foreach (var key in flags.Keys.ToArray())
        {
            if (!config.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw)) continue;
            if (!bool.TryParse(raw.Trim(), out var value))
                return (null, $"The setting {key} must be true or false.");
            flags[key] = value;
        }

        var seconds = 10;
        if (config.TryGetValue(DenonAvrPluginFactory.PollIntervalKey, out var rawSeconds) && !string.IsNullOrWhiteSpace(rawSeconds)
            && !int.TryParse(rawSeconds.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds))
            return (null, "The poll interval must be a whole number of seconds.");
        if (seconds is < MinPollSeconds or > MaxPollSeconds)
        {
            var clamped = Math.Clamp(seconds, MinPollSeconds, MaxPollSeconds);
            LogPollIntervalAdjusted(logger, instanceId, seconds, clamped);
            seconds = clamped;
        }

        return (new DenonAvrOptions(
            hostName,
            flags[DenonAvrPluginFactory.Zone2Key],
            flags[DenonAvrPluginFactory.Zone3Key],
            flags[DenonAvrPluginFactory.ShowAllSourcesKey],
            flags[DenonAvrPluginFactory.UseTelnetKey],
            TimeSpan.FromSeconds(seconds)), null);
    }

    private static string? HostProblem(string value)
    {
        const string notPlain = "The receiver address must be an IP address or a host name without a scheme, port, path or zone index.";
        const string ambiguous =
            "The receiver address is ambiguous: a part with a leading zero, a short form, a hexadecimal or a plain number is read " +
            "differently by different programs. Write four decimal numbers without leading zeros, for example 192.0.2.40.";
        switch (Uri.CheckHostName(value))
        {
            case UriHostNameType.Dns:
                return EndsInNumber(value) ? ambiguous : null;
            case UriHostNameType.IPv4 when IPAddress.TryParse(value, out var address):
                return address.ToString() == value ? AddressProblem(address) : ambiguous;
            case UriHostNameType.IPv6 when value.IndexOfAny(['%', '[']) < 0 && IPAddress.TryParse(value, out var address):
                return AddressProblem(address);
            default:
                return notPlain;
        }
    }

    private static string? AddressProblem(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var oneDevice = address.AddressFamily == AddressFamily.InterNetworkV6
            ? !address.IsIPv6Multicast && !address.Equals(IPAddress.IPv6Any)
            : address.GetAddressBytes()[0] is > 0 and < 224;
        return oneDevice
            ? null
            : "The receiver address must belong to one device; a multicast, broadcast, reserved or unspecified address does not.";
    }

    private static bool EndsInNumber(string value)
    {
        var last = value.TrimEnd('.').Split('.')[^1];
        return last.All(char.IsAsciiDigit)
            || (last.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && last.Skip(2).All(char.IsAsciiHexDigit));
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (options is null)
        {
            LogNotStarted(logger, instanceId, configurationError!);
            return;
        }

        http = egress?.CreateHttpClient(new PluginHttpClientOptions { Timeout = HttpTimeout });
        if (http is null)
        {
            LogNotStarted(logger, instanceId, "No http.outbound permission is granted, so the receiver cannot be reached.");
            return;
        }

        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connected = false;
        try
        {
            connected = await TryConnectAsync(options, cts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cts.IsCancellationRequested)
        {
            LogConnectFailed(logger, ex, instanceId);
        }

        if (!connected) leaseRetry.Schedule(LeaseResource, options, cts.Token);
    }

    private async Task<bool> TryConnectAsync(DenonAvrOptions target, CancellationToken ct)
    {
        await connectGate.WaitAsync(ct);
        try
        {
            if (receiver is not null || http is null) return true;

            IPluginConnectionLease? lease = null;
            if (ownership is not null)
            {
                lease = await ownership.TryAcquireAsync(LeaseResource, ct);
                if (lease is null)
                {
                    LogNoLease(logger, instanceId);
                    return false;
                }
            }

            var created = new DenonAvrReceiver(target, http, host, lease, Endpoints, identity, Clock, EvictAsync)
            {
                FenceInterval = OwnershipFenceInterval,
                TelnetReconnectInterval = TelnetReconnectInterval,
                TelnetIdleInterval = TelnetIdleInterval,
                ReadingGap = ReadingGap,
                ConfirmationLifetime = ConfirmationLifetime,
                SoundModeRecheck = SoundModeRecheck,
                SoundModeWindow = SoundModeWindow,
                PowerOnSoundModeWindow = PowerOnSoundModeWindow,
                SoundModeSettleTime = SoundModeSettleTime,
            };
            receiver = created;
            created.Start();
            return true;
        }
        finally
        {
            connectGate.Release();
        }
    }

    private async Task EvictAsync()
    {
        if (!await ReleaseReceiverAsync()) return;
        if (options is not null && cts is { IsCancellationRequested: false })
            leaseRetry.Schedule(LeaseResource, options, cts.Token);
    }

    private async Task<bool> ReleaseReceiverAsync()
    {
        await connectGate.WaitAsync(CancellationToken.None);
        try
        {
            if (Interlocked.Exchange(ref receiver, null) is not { } released) return false;
            await released.DisposeAsync();
            return true;
        }
        finally
        {
            connectGate.Release();
        }
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (DenonAvrStateMapper.ZoneOf(deviceSourceId) is not { } zone)
            throw new InvalidOperationException($"'{deviceSourceId}' is not a zone of this receiver.");

        if (receiver is { } local)
            await local.SendAsync(zone, command, cancellationToken);
        else if (ownership is not null && options is not null)
            await HolderCommand.SendAsync(
                ct => ownership.SendDeviceCommandToHolderAsync(LeaseResource, deviceSourceId, command, ct),
                $"the receiver at {options.Host}", "the command", cancellationToken);
        else
            throw new InvalidOperationException(
                $"The receiver is not connected, so the command was not sent. {configurationError}".TrimEnd());
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(
            "The Denon and Marantz plugin takes typed canonical commands only (SendDeviceCommandAsync with a DeviceCommand).");

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (receiver is { } local)
            await local.PollOnceAsync(cancellationToken);
        else if (ownership is not null && options is not null && cts is not null)
            await HolderCommand.SendAsync(
                ct => ownership.TriggerResyncOnHolderAsync(LeaseResource, ct),
                $"the receiver at {options.Host}", "the resync", cancellationToken);
    }

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;
        if (configurationError is not null)
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, configurationError, now);
        if (egress is null)
            return new PluginHealthReport(PluginHealthStatus.NotConfigured,
                "The http.outbound permission is not granted, so the receiver cannot be reached.", now);
        if (receiver is not { } local)
            return new PluginHealthReport(PluginHealthStatus.Healthy, "Another replica holds the receiver.", now);
        if (!local.Online)
            return new PluginHealthReport(PluginHealthStatus.Degraded,
                local.LastError ?? $"Waiting for the first answer of the receiver at {options!.Host}.", now);
        var missing = local.GetMissingZones();
        if (missing.Count > 0)
            return new PluginHealthReport(PluginHealthStatus.Degraded,
                $"The receiver reports no zone {string.Join(" or ", missing.Order())}; turn the zone off in the configuration.", now);
        return new PluginHealthReport(PluginHealthStatus.Healthy,
            $"{local.Profile?.FriendlyName} online, {local.Zones.Count} zone(s).", now);
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        var local = receiver;
        IReadOnlyDictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["holdsReceiver"] = local is not null,
            ["online"] = local?.Online ?? false,
            ["httpPort"] = local?.Profile?.Port,
            ["interface"] = local?.Profile is { } profile ? (profile.CommandInterface ? "commands" : "status documents") : null,
            ["model"] = local?.Profile?.Info?.ModelName,
            ["telnetConnected"] = local?.TelnetConnected ?? false,
            ["lastError"] = local?.LastError,
            ["zones"] = local?.Zones.ToDictionary(
                pair => DenonAvrStateMapper.SourceId(pair.Key),
                pair => (object?)new Dictionary<string, object?>
                {
                    ["on"] = pair.Value.Reading.On,
                    ["source"] = pair.Value.Reading.SourceCode,
                    ["volumeDecibel"] = pair.Value.Reading.VolumeDecibel,
                    ["soundModeReported"] = pair.Value.SoundModeReported,
                }),
        };
        return Task.FromResult(data);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (cts is not null) await cts.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await leaseRetry.StopAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await ReleaseReceiverAsync();
        http?.Dispose();
        http = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        cts?.Dispose();
        cts = null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr:{Id}] {Reason} The plugin does not start.")]
    private static partial void LogNotStarted(ILogger logger, Guid id, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr:{Id}] the poll interval of {Configured} s is outside 2 to 3600 s; {Used} s is used.")]
    private static partial void LogPollIntervalAdjusted(ILogger logger, Guid id, int configured, int used);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[denonavr:{Id}] this replica has no lease for the receiver; not connecting.")]
    private static partial void LogNoLease(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr:{Id}] connecting the receiver failed; retrying.")]
    private static partial void LogConnectFailed(ILogger logger, Exception exception, Guid id);
}
