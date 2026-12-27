using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.Sonos;

internal sealed partial class SonosPlugin : IInputPlugin, IPluginDiagnostics
{
    internal static readonly TimeSpan HttpTimeout = SonosSoapClient.MusicServiceTimeout + TimeSpan.FromSeconds(5);

    private readonly Guid instanceId;
    private readonly IPluginHostServices host;
    private readonly ILogger logger;
    private readonly IPluginConnectionOwnership? ownership;
    private readonly IHttpEgress? egress;

    private readonly bool ssdpScan;
    private readonly string? configurationError;
    private readonly int scanIntervalMinutes;
    private readonly int pollIntervalSeconds;
    private readonly IReadOnlyList<Uri> staticLocations;

    private readonly ConcurrentDictionary<string, SonosSpeaker> speakers = new();
    private readonly ConcurrentDictionary<string, SonosSpeakerDescription> known = new();
    private readonly ConnectionLeaseRetry<SonosSpeakerDescription> leaseRetry;
    private readonly ConcurrentDictionary<Task, byte> releases = new();
    private DateTimeOffset? lastDiscoveryAt;
    private System.Net.Http.HttpClient? http;
    private SonosSoapClient? soap;
    private CancellationTokenSource? cts;
    private Task? discoveryLoop;

    internal TimeSpan OwnershipFenceInterval { get; set; } = TimeSpan.FromSeconds(30);
    internal Func<CancellationToken, Task<IReadOnlyList<Uri>>> SsdpSearch { get; init; } = SonosDiscovery.SearchLanAsync;
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal TimeSpan LeaseRetryInterval
    {
        get => leaseRetry.Interval;
        set => leaseRetry.Interval = value;
    }

    public SonosPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.host = host;
        logger = host.Logger;
        ownership = host.TryGet<IPluginConnectionOwnership>();
        egress = host.TryGet<IHttpEgress>();
        leaseRetry = new ConnectionLeaseRetry<SonosSpeakerDescription>(TryConnectAsync, logger, $"sonos:{instanceId}");

        var discoveryMode = config.TryGetValue(SonosPluginFactory.DiscoveryModeKey, out var mode) && !string.IsNullOrWhiteSpace(mode)
            ? mode
            : SonosPluginFactory.DiscoveryModeBoth;
        ssdpScan = discoveryMode is SonosPluginFactory.DiscoveryModeBoth;
        if (!ssdpScan && discoveryMode is not SonosPluginFactory.DiscoveryModeStaticOnly)
            configurationError =
                $"Discovery mode is not one of {SonosPluginFactory.DiscoveryModeBoth}, {SonosPluginFactory.DiscoveryModeStaticOnly}.";

        scanIntervalMinutes = IntervalOf(config, SonosPluginFactory.ScanIntervalKey, 5, 1440);
        pollIntervalSeconds = IntervalOf(config, SonosPluginFactory.PollIntervalKey, 10, 3600);

        var entries = (config.GetValueOrDefault(SonosPluginFactory.StaticSpeakersKey) ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var locations = entries.Select(SonosDiscovery.StaticLocation).ToList();
        staticLocations = locations.OfType<Uri>().ToList();
        if (locations.Contains(null))
            configurationError ??=
                "A static speaker is not a plain host name or IP address, optionally followed by a port. Write each as it is shown in the Sonos app, e.g. 192.0.2.50.";
    }

    private int IntervalOf(IReadOnlyDictionary<string, string> config, string key, int fallback, int max)
    {
        if (!config.TryGetValue(key, out var text) || string.IsNullOrWhiteSpace(text)) return fallback;

        var isNumber = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value);
        if (isNumber && value >= 1 && value <= max) return value;

        var used = isNumber ? Math.Clamp(value, 1, max) : fallback;
        logger.LogWarning("[sonos:{Id}] {Key} is not a whole number from 1 to {Max}; using {Used}.", instanceId, key, max, used);
        return used;
    }

    public bool SupportsTypedCommands => true;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (configurationError is not null)
        {
            logger.LogWarning("[sonos:{Id}] {Error} The plugin does not start.", instanceId, configurationError);
            return Task.CompletedTask;
        }

        http = egress?.CreateHttpClient(new PluginHttpClientOptions { Timeout = HttpTimeout });
        if (http is null)
        {
            logger.LogWarning("[sonos:{Id}] no http.outbound egress granted; the plugin cannot reach speakers.", instanceId);
            return Task.CompletedTask;
        }

        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = cts.Token;
        soap = new SonosSoapClient(http, Clock);
        var discovery = new SonosDiscovery(soap, logger, ssdpScan ? SsdpSearch : _ => Task.FromResult<IReadOnlyList<Uri>>([]));
        discoveryLoop = Task.Run(() => RunDiscoveryLoopAsync(discovery, token), token);
        return Task.CompletedTask;
    }

    private async Task RunDiscoveryLoopAsync(SonosDiscovery discovery, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await DiscoverOnceAsync(discovery, token);
                await Task.Delay(TimeSpan.FromMinutes(scanIntervalMinutes), Clock, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[sonos:{Id}] discovery failed", instanceId);
                try { await Task.Delay(TimeSpan.FromMinutes(scanIntervalMinutes), Clock, token); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    internal async Task DiscoverOnceAsync(SonosDiscovery discovery, CancellationToken token)
    {
        var found = (await discovery.DiscoverAsync(token)).ToDictionary(d => d.Uid, StringComparer.Ordinal);
        foreach (var location in staticLocations)
            await discovery.ResolveHouseholdAsync(location, found, token);

        foreach (var description in found.Values)
            known[description.Uid] = description;
        foreach (var description in found.Values)
            await ConnectAsync(description);
        lastDiscoveryAt = Clock.GetUtcNow();
    }

    internal async Task ConnectAsync(SonosSpeakerDescription description)
    {
        known[description.Uid] = description;
        if (speakers.TryGetValue(description.Uid, out var existing))
        {
            if (existing.Description == description) return;
            if (!speakers.TryRemove(KeyValuePair.Create(description.Uid, existing))) return;
            LogSpeakerMoved(logger, instanceId, description.Uid, existing.Description.BaseUrl, description.BaseUrl);
            await existing.DisposeAsync();
        }

        if (leaseRetry.TryUpdate(description.Uid, description)) return;

        var token = cts!.Token;
        var connected = false;
        try
        {
            connected = await TryConnectAsync(description.Uid, description, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[sonos:{Id}] connecting {Uid} failed; retrying.", instanceId, description.Uid);
        }

        if (!connected)
            leaseRetry.Schedule(description.Uid, description, token);
    }

    private async Task<bool> TryConnectAsync(string uid, SonosSpeakerDescription description, CancellationToken ct)
    {
        if (speakers.ContainsKey(uid)) return true;

        IPluginConnectionLease? lease = null;
        if (ownership is not null)
        {
            lease = await ownership.TryAcquireAsync(uid, ct);
            if (lease is null)
            {
                LogNoLease(logger, instanceId, uid);
                return false;
            }
        }

        var speaker = new SonosSpeaker(description, soap!, host, lease, logger, Clock,
            modelOf: other => known.TryGetValue(other, out var d) ? d.ModelName : null,
            onLeaseLost: ReleaseAsync) { FenceInterval = OwnershipFenceInterval };

        if (speakers.TryAdd(uid, speaker))
            _ = speaker.StartAsync(TimeSpan.FromSeconds(pollIntervalSeconds), ct);
        else
            await speaker.DisposeAsync();

        return true;
    }

    private async Task ReleaseAsync(SonosSpeaker speaker)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        releases.TryAdd(done.Task, 0);
        var released = false;
        try
        {
            if (speakers.TryRemove(KeyValuePair.Create(speaker.Uid, speaker)))
            {
                await speaker.DisposeAsync();
                released = true;
            }
        }
        finally
        {
            done.TrySetResult();
            releases.TryRemove(done.Task, out _);
        }

        if (released && cts is { IsCancellationRequested: false })
            leaseRetry.Schedule(speaker.Uid, speaker.Description, cts.Token);
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (speakers.TryGetValue(deviceSourceId, out var speaker))
            await speaker.SendTypedCommandAsync(command, cancellationToken);
        else if (ownership is not null)
            await HolderCommand.SendAsync(
                ct => ownership.SendDeviceCommandToHolderAsync(deviceSourceId, deviceSourceId, command, ct),
                $"Sonos speaker '{deviceSourceId}'", "the command", cancellationToken);
        else
            throw new InvalidOperationException(
                $"Sonos speaker '{deviceSourceId}' is not connected. It was not found by discovery, or discovery has not finished yet.");
    }

    public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "The Sonos plugin accepts typed canonical commands only. The vendor properties (sonos.*) are read-only.");

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        foreach (var speaker in speakers.Values)
            await speaker.PollOnceAsync(forceFavorites: true, cancellationToken);
    }

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;
        if (configurationError is not null)
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, configurationError, now);
        if (egress is null)
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, "No http.outbound egress granted", now);
        var online = speakers.Values.Count(s => s.Online);
        var total = speakers.Count;
        return total > online
            ? new PluginHealthReport(PluginHealthStatus.Degraded, $"{online}/{total} speakers online", now)
            : new PluginHealthReport(PluginHealthStatus.Healthy, $"{online} speakers online", now);
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        IReadOnlyDictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["knownSpeakerCount"] = known.Count,
            ["polledSpeakerCount"] = speakers.Count,
            ["onlineSpeakerCount"] = speakers.Values.Count(s => s.Online),
            ["lastDiscoveryAt"] = lastDiscoveryAt,
            ["speakers"] = speakers.Values.ToDictionary(
                s => s.Uid,
                s => new Dictionary<string, object?>
                {
                    ["room"] = s.Description.RoomName,
                    ["model"] = s.Description.ModelName,
                    ["online"] = s.Online,
                    ["state"] = s.LastState,
                }),
        };
        return Task.FromResult(data);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (cts is not null) await cts.CancelAsync();
        await leaseRetry.StopAsync();
        if (discoveryLoop is not null)
            await discoveryLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (var speaker in speakers.Values) await speaker.DisposeAsync();
        speakers.Clear();
        await Task.WhenAll(releases.Keys).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        http?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        cts?.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[sonos:{Id}] {Uid} moved from {OldUrl} to {Url}; reconnecting.")]
    private static partial void LogSpeakerMoved(ILogger logger, Guid id, string uid, Uri oldUrl, Uri url);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[sonos:{Id}] speaker {Uid} has no lease for this replica; not connecting.")]
    private static partial void LogNoLease(ILogger logger, Guid id, string uid);
}
