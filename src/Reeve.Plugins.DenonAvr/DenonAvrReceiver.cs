using System.Collections.Concurrent;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Plugins.DenonAvr;

internal sealed record DenonAvrOptions(
    string Host, bool Zone2, bool Zone3, bool ShowAllSources, bool UseTelnet, TimeSpan PollInterval)
{
    public IEnumerable<int> Zones
    {
        get
        {
            yield return 1;
            if (Zone2) yield return 2;
            if (Zone3) yield return 3;
        }
    }
}

internal sealed partial class DenonAvrReceiver : IAsyncDisposable
{
    private static readonly string[] StateCommands =
    [
        DenonAvrXml.PowerStatus, DenonAvrXml.SourceStatus, DenonAvrXml.VolumeStatus, DenonAvrXml.MuteStatus,
        DenonAvrXml.SoundModeStatus,
    ];

    private static readonly string[] SourceCommands = [DenonAvrXml.RenamedSources, DenonAvrXml.DeletedSources];

    private readonly DenonAvrOptions options;
    private readonly DenonAvrClient client;
    private readonly IPluginHostServices host;
    private readonly IPluginConnectionLease? lease;
    private readonly ILogger logger;
    private readonly TimeProvider clock;
    private readonly Func<Task> onLeaseLost;
    private readonly int telnetPort;
    private readonly IReadOnlyList<int> httpPorts;

    private readonly ConcurrentDictionary<int, DenonAvrZoneState> zones = new();
    private readonly Dictionary<int, string> published = [];
    private readonly HashSet<int> missingZones = [];
    private readonly HashSet<int> onlineZones = [];
    private readonly SemaphoreSlim pollGate = new(1, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly CancellationToken stopping;

    private TaskCompletionSource refreshRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DenonAvrTelnetListener? telnet;
    private DenonAvrProfile? profile;
    private bool identified;
    private Task? pollLoop;
    private Task? telnetLoop;
    private Task? fenceLoop;
    private volatile bool online;
    private volatile bool paused;
    private volatile string? lastError;
    private int disposed;

    public DenonAvrReceiver(
        DenonAvrOptions options, HttpClient http, IPluginHostServices host, IPluginConnectionLease? lease,
        DenonAvrEndpoints endpoints, TimeProvider clock, Func<Task> onLeaseLost)
    {
        this.options = options;
        this.host = host;
        this.lease = lease;
        this.clock = clock;
        this.onLeaseLost = onLeaseLost;
        logger = host.Logger;
        stopping = stop.Token;
        client = new DenonAvrClient(http, options.Host);
        httpPorts = endpoints.HttpPorts;
        telnetPort = endpoints.TelnetPort;
    }

    public TimeSpan FenceInterval { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan TelnetReconnectInterval { get; init; } = TimeSpan.FromSeconds(30);

    public bool Online => online;

    public string? LastError => lastError;

    public DenonAvrProfile? Profile => profile;

    public bool TelnetConnected => telnet?.Connected ?? false;

    public IReadOnlyCollection<int> GetMissingZones()
    {
        lock (missingZones) return missingZones.ToArray();
    }

    public IReadOnlyDictionary<int, DenonAvrZoneState> Zones => zones;

    public void Start()
    {
        var token = stopping;
        pollLoop = Task.Run(() => PollLoopAsync(token), CancellationToken.None);
        if (options.UseTelnet)
        {
            telnet = new DenonAvrTelnetListener(options.Host, telnetPort, RequestRefresh, logger, clock)
            {
                ReconnectInterval = TelnetReconnectInterval,
            };
            telnetLoop = Task.Run(() => telnet.RunAsync(token), CancellationToken.None);
        }
        if (lease is not null)
            fenceLoop = Task.Run(() => FenceLoopAsync(lease, token), CancellationToken.None);
    }

    public void RequestRefresh() => Volatile.Read(ref refreshRequested).TrySetResult();

    public async Task SendAsync(int zone, DeviceCommand command, CancellationToken ct)
    {
        if (GetMissingZones().Contains(zone))
            throw new InvalidOperationException($"The receiver at {options.Host} reports no zone {zone}, so the command was not sent.");
        if (profile is not { } current || !zones.TryGetValue(zone, out var state))
            throw new InvalidOperationException(
                $"The receiver at {options.Host} has not answered yet, so the command was not sent. {lastError}".TrimEnd());

        var plan = DenonAvrCommandTranslator.Translate(command, state);
        try
        {
            foreach (var request in plan.Requests)
                await client.SendAsync(current.Port, request, ct);
            if (plan.Playback != DenonAvrPlaybackEffect.None)
                paused = plan.Playback == DenonAvrPlaybackEffect.Paused;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The receiver at {options.Host} did not confirm the command in time. It may have been executed.", ex);
        }
        finally
        {
            RequestRefresh();
        }
    }

    public async Task PollOnceAsync(CancellationToken ct)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        try
        {
            await ReadAndPublishAsync(either.Token);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested && !ct.IsCancellationRequested)
        {
        }
    }

    private async Task ReadAndPublishAsync(CancellationToken ct)
    {
        await pollGate.WaitAsync(ct);
        try
        {
            if (!identified || profile is null) profile = await ProbeAsync(ct);
            var states = await ReadAsync(profile, ct);
            identified = true;
            lastError = null;
            await PublishAsync(profile, states, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            lastError = ex is OperationCanceledException
                ? $"The receiver at {options.Host} did not answer in time."
                : $"The receiver at {options.Host} could not be read: {ex.Message}";
            LogPollFailed(logger, options.Host, ex.Message);
            identified = false;
            if (online) telnet?.Reconnect();
            online = false;
            await MarkOfflineAsync(onlineZones.ToArray(), ct);
        }
        finally
        {
            pollGate.Release();
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref refreshRequested, signal);
            try
            {
                await ReadAndPublishAsync(ct);
                await signal.Task.WaitAsync(options.PollInterval, clock, ct);
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogPollLoopFailed(logger, ex, options.Host);
                try { await Task.Delay(options.PollInterval, clock, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task<DenonAvrProfile> ProbeAsync(CancellationToken ct)
    {
        Exception? unreachable = null;
        var unreachablePorts = 0;
        foreach (var port in httpPorts)
        {
            try
            {
                var body = await client.TryGetAsync(port, DenonAvrClient.DeviceInfoPath, ct);
                if (body is not null && DenonAvrXml.ParseDeviceInfo(body) is { HasCommandInterface: true } info)
                    return await DescribeAsync(port, info, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException
                || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                unreachable = ex;
                unreachablePorts++;
            }
        }

        if (unreachablePorts == httpPorts.Count && unreachable is not null)
            throw new HttpRequestException($"no HTTP port of the receiver answered ({unreachable.Message})", unreachable);
        return await DescribeAsync(httpPorts[0], null, ct);
    }

    private async Task<DenonAvrProfile> DescribeAsync(int port, DenonAvrDeviceInfo? info, CancellationToken ct)
    {
        if (info is not null
            && await client.TryPostCommandsAsync(port, [DenonAvrXml.FriendlyName], ct) is { } answer
            && TryParseCommands(answer, [DenonAvrXml.FriendlyName]) is { } answers)
        {
            var named = new DenonAvrProfile(port, info, true, DenonAvrXml.ReadFriendlyName(answers) ?? DefaultName(info));
            LogIdentified(logger, options.Host, port, "the command interface", named.FriendlyName);
            return named;
        }

        var mainZone = await client.TryGetAsync(port, DenonAvrClient.MainZonePath, ct);
        var name = DenonAvrXml.ParseStatus(mainZone)?.FriendlyName ?? DefaultName(info);
        LogIdentified(logger, options.Host, port, "the status documents", name);
        return new DenonAvrProfile(port, info, false, name);
    }

    private static string DefaultName(DenonAvrDeviceInfo? info) => info?.ModelName?.TrimStart('*') ?? "Denon AVR";

    private static IReadOnlyDictionary<string, XElement>? TryParseCommands(string xml, IReadOnlyList<string> commands)
    {
        try
        {
            return DenonAvrXml.ParseCommandResponse(xml, commands);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private Task<IReadOnlyList<DenonAvrZoneState>> ReadAsync(DenonAvrProfile current, CancellationToken ct) =>
        current.CommandInterface ? ReadCommandsAsync(current, ct) : ReadStatusAsync(current, ct);

    private async Task<IReadOnlyList<DenonAvrZoneState>> ReadCommandsAsync(DenonAvrProfile current, CancellationToken ct)
    {
        var answers = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var commands in new[] { StateCommands, SourceCommands })
        {
            var body = await client.TryPostCommandsAsync(current.Port, commands, ct)
                ?? throw new InvalidDataException("The receiver refused a command request it accepted before.");
            foreach (var (command, answer) in DenonAvrXml.ParseCommandResponse(body, commands))
                answers[command] = answer;
        }

        var changes = DenonAvrXml.ReadSourceChanges(answers);
        var soundMode = DenonAvrXml.ReadSoundMode(answers);
        var states = new List<DenonAvrZoneState>();
        foreach (var zone in options.Zones)
        {
            var reading = DenonAvrXml.ReadZone(answers, zone);
            if (zone == 1 && !DenonAvrXml.HasZone(answers, zone))
                throw new InvalidDataException("The receiver did not answer with the power of its main zone.");
            if (zone != 1 && reading.On is null)
            {
                NoteMissingZone(zone);
                continue;
            }

            var functions = current.Info?.SourcesByZone.GetValueOrDefault(zone) ?? [];
            var sources = DenonAvrSourceList.Build(functions, changes, mapFunctionNames: true, options.ShowAllSources);
            states.Add(await CompleteAsync(current, zone, reading, sources, soundMode, ct));
        }

        return states;
    }

    private async Task<IReadOnlyList<DenonAvrZoneState>> ReadStatusAsync(DenonAvrProfile current, CancellationToken ct)
    {
        var states = new List<DenonAvrZoneState>();
        IReadOnlySet<string> hidden = new HashSet<string>();
        foreach (var zone in options.Zones)
        {
            var status = await client.TryGetAsync(current.Port, DenonAvrClient.ZoneStatusPath(zone), ct);
            var mainZone = zone == 1 ? await client.TryGetAsync(current.Port, DenonAvrClient.MainZonePath, ct) : null;
            var document = DenonAvrXml.ParseStatus(status, mainZone);
            if (zone == 1)
                hidden = document?.Changes.Deleted
                    ?? throw new InvalidDataException("The receiver did not answer with its main zone status.");
            if (document is null || (zone != 1 && document.Zone.On is null))
            {
                NoteMissingZone(zone);
                continue;
            }

            var changes = document.Changes with { Deleted = document.Changes.Deleted.Union(hidden).ToHashSet(StringComparer.Ordinal) };
            var described = current.Info?.SourcesByZone.GetValueOrDefault(zone);
            var sources = described is { Count: > 0 }
                ? DenonAvrSourceList.Build(described, changes, mapFunctionNames: true, options.ShowAllSources)
                : DenonAvrSourceList.Build(document.Functions, changes, mapFunctionNames: false, options.ShowAllSources);
            states.Add(await CompleteAsync(current, zone, document.Zone, sources, document.SoundMode, ct));
        }

        return states;
    }

    private async Task<DenonAvrZoneState> CompleteAsync(
        DenonAvrProfile current, int zone, DenonAvrZoneReading reading, DenonAvrSourceList sources, string? soundMode,
        CancellationToken ct)
    {
        var state = new DenonAvrZoneState(zone, reading, sources, zone == 1 ? soundMode : null, null, paused,
            current.ReportsNowPlaying);
        if (!state.HasNowPlaying || reading.On != true || !state.NetworkAudioSelected)
        {
            if (zone == 1) paused = false;
            return state with { Paused = false };
        }

        var body = await client.TryGetAsync(current.Port, DenonAvrClient.NowPlayingPath, ct);
        var nowPlaying = body is null ? null : DenonAvrXml.ParseNowPlaying(body);
        if (nowPlaying is not { Playing: true }) paused = false;
        return state with { NowPlaying = nowPlaying, Paused = paused };
    }

    private void NoteMissingZone(int zone)
    {
        bool first;
        lock (missingZones) first = missingZones.Add(zone);
        if (first) LogMissingZone(logger, options.Host, zone);
    }

    private async Task PublishAsync(DenonAvrProfile current, IReadOnlyList<DenonAvrZoneState> states, CancellationToken ct)
    {
        var present = states.Select(state => state.Zone).ToHashSet();
        lock (missingZones) missingZones.ExceptWith(present);
        await MarkOfflineAsync(onlineZones.Except(present).ToArray(), ct);

        foreach (var state in states)
        {
            var sourceId = DenonAvrStateMapper.SourceId(state.Zone);
            var signature = DenonAvrStateMapper.Signature(current.FriendlyName, state);
            if (!published.TryGetValue(state.Zone, out var known) || known != signature)
            {
                await host.DeviceEvents.DeviceDiscoveredAsync(DenonAvrStateMapper.Discover(current.FriendlyName, state), ct);
                await host.DeviceEvents.DeviceCapabilitiesChangedAsync(sourceId, DenonAvrStateMapper.Describe(state), ct);
                published[state.Zone] = signature;
            }

            zones[state.Zone] = state;
            if (onlineZones.Add(state.Zone))
                await host.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, true, ct);
            await host.DeviceEvents.DeviceStateChangedAsync(
                sourceId, DenonAvrStateMapper.Map(current.FriendlyName, state), null, ct);
        }

        online = true;
    }

    private async Task MarkOfflineAsync(IReadOnlyList<int> reported, CancellationToken ct)
    {
        foreach (var zone in reported)
        {
            onlineZones.Remove(zone);
            try
            {
                await host.DeviceEvents.DeviceAvailabilityChangedAsync(DenonAvrStateMapper.SourceId(zone), false, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                LogAvailabilityFailed(logger, ex, options.Host);
            }
        }
    }

    private async Task FenceLoopAsync(IPluginConnectionLease held, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(FenceInterval, clock, ct);

                bool owned;
                try
                {
                    owned = await held.IsStillOwnedAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    LogOwnershipProbeFailed(logger, ex, options.Host);
                    owned = false;
                }

                if (owned) continue;
                LogLeaseLost(logger, options.Host);
                _ = Task.Run(async () =>
                {
                    try { await onLeaseLost(); }
                    catch (Exception ex) { LogEvictionFailed(logger, ex, options.Host); }
                }, CancellationToken.None);
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        await stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (var loop in new[] { pollLoop, telnetLoop, fenceLoop })
            if (loop is not null) await loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await pollGate.WaitAsync(CancellationToken.None);
        pollGate.Release();

        if (lease is not null)
        {
            try { await lease.DisposeAsync(); }
            catch (Exception ex) { LogEvictionFailed(logger, ex, options.Host); }
        }

        stop.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[denonavr] {Host} answers on port {Port} through {Interface} as '{Name}'.")]
    private static partial void LogIdentified(ILogger logger, string host, int port, string @interface, string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] reading {Host} failed ({Reason}); its zones are marked offline until it answers.")]
    private static partial void LogPollFailed(ILogger logger, string host, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "[denonavr] the poll of {Host} failed unexpectedly; it is repeated.")]
    private static partial void LogPollLoopFailed(ILogger logger, Exception exception, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] {Host} reports no zone {Zone}; turn the zone off in the configuration or check the receiver.")]
    private static partial void LogMissingZone(ILogger logger, string host, int zone);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] reporting {Host} as offline failed.")]
    private static partial void LogAvailabilityFailed(ILogger logger, Exception exception, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] the ownership probe for {Host} failed; the lease counts as lost.")]
    private static partial void LogOwnershipProbeFailed(ILogger logger, Exception exception, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] the lease for {Host} is lost; the connection is dropped so another replica can take it.")]
    private static partial void LogLeaseLost(ILogger logger, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[denonavr] releasing {Host} failed.")]
    private static partial void LogEvictionFailed(ILogger logger, Exception exception, string host);
}

internal sealed record DenonAvrEndpoints(IReadOnlyList<int> HttpPorts, int TelnetPort)
{
    public static readonly DenonAvrEndpoints Default =
        new([DenonAvrProfile.LegacyPort, DenonAvrProfile.HeosPort], 23);
}
