using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.Building;

namespace Reeve.Plugins.Cast;

internal sealed partial class CastDeviceConnection : IAsyncDisposable
{
    private readonly string sourceId;
    private readonly string friendlyName;
    private readonly IPluginHostServices host;
    private readonly IPluginConnectionLease? lease;
    private readonly ILogger logger;
    private readonly Func<Task> onLeaseLost;
    private readonly CastChannelClient client;
    private readonly TimeProvider clock;

    private readonly ConcurrentDictionary<string, string> seenApps =
        new(StringComparer.OrdinalIgnoreCase);

    private string? latestReceiverJson;
    private string? latestMediaJson;

    private volatile bool discoveredEmitted;
    private int disposed;
    private readonly SemaphoreSlim reporting = new(1, 1);
    private bool? wanted;
    private bool? announced;

    private CancellationTokenSource? fenceCts;

    internal static readonly TimeSpan LeaseProbeTimeout = TimeSpan.FromSeconds(3);

    internal static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(5);

    internal TimeSpan FenceInterval { get; set; } = TimeSpan.FromSeconds(30);

    public string SourceId => sourceId;
    public (string Host, int Port) Address { get; }
    public bool IsConnected => client.IsConnected;
    public bool IsOwned => lease is not null;
    public string? LastState { get; private set; }
    public string? ActiveApp { get; private set; }

    public CastDeviceConnection(
        string sourceId,
        string friendlyName,
        string deviceHost,
        int port,
        int heartbeatSeconds,
        IPluginHostServices pluginHost,
        IPluginConnectionLease? lease,
        ILogger logger,
        Func<Task> onLeaseLost,
        CastDeviceAuthenticator authenticator,
        bool allowUnverifiedDevices,
        CastDeviceIdentity? identity,
        TimeProvider clock)
    {
        this.sourceId = sourceId;
        this.friendlyName = friendlyName;
        this.host = pluginHost;
        this.lease = lease;
        this.logger = logger;
        this.onLeaseLost = onLeaseLost;
        this.clock = clock;
        Address = (deviceHost, port);

        client = new CastChannelClient(deviceHost, port, heartbeatSeconds, logger)
        {
            Authenticator = authenticator,
            AllowUnverifiedDevices = allowUnverifiedDevices,
            Identity = identity,
            Clock = clock,
        };

        client.OnReceiverStatus += async (json, ct) =>
        {
            latestReceiverJson = json;
            var grew = UpdateSeenApps(json);
            await EmitAsync(grew, ct);
        };

        client.OnMediaStatus += async (json, ct) =>
        {
            latestMediaJson = json;
            await EmitAsync(grew: false, ct);
        };

        client.OnConnected += ct => ReportAvailabilityAsync(online: true, ct);
        client.OnDisconnected += () => ReportAvailabilityAsync(online: false, CancellationToken.None);
    }

    public Task StartAsync(CancellationToken ct)
    {
        fenceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = FenceLoopAsync(fenceCts.Token);
        return client.StartAsync(ct);
    }

    private async Task FenceLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(FenceInterval, clock, ct);

                var owned = await ProbeLeaseAsync(ct);
                if (owned is true) await CatchUpAsync(ct);
                if (owned is false)
                {
                    logger.LogWarning(
                        "[Cast:{Source}] Ownership lease lost; disconnecting so a peer can reclaim it.",
                        sourceId);
                    await onLeaseLost();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Cast:{Source}] Ownership fence loop failed.", sourceId);
        }
    }

    private async Task<bool?> ProbeLeaseAsync(CancellationToken ct)
    {
        if (lease is null) return true;
        using var limit = new CancellationTokenSource(LeaseProbeTimeout, clock);
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            return await lease.IsStillOwnedAsync(probe.Token).WaitAsync(probe.Token);
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[Cast:{Source}] Ownership probe did not answer within {Seconds} s.", sourceId, LeaseProbeTimeout.TotalSeconds);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[Cast:{Source}] Ownership probe failed; treating lease as lost.", sourceId);
            return false;
        }
    }

    private async Task ReportAvailabilityAsync(bool online, CancellationToken ct)
    {
        await reporting.WaitAsync(ct);
        try
        {
            wanted = online;
            if (await ProbeLeaseAsync(ct) is true) await AnnounceAsync(ct);
        }
        finally
        {
            reporting.Release();
        }
    }

    private async Task CatchUpAsync(CancellationToken ct)
    {
        await reporting.WaitAsync(ct);
        try
        {
            if (!await AnnounceAsync(ct) || announced is not true) return;
        }
        finally
        {
            reporting.Release();
        }

        await EmitAsync(grew: false, ct);
    }

    private async Task<bool> AnnounceAsync(CancellationToken ct)
    {
        if (wanted is not { } online || online == announced) return false;
        using var limit = new CancellationTokenSource(ReportTimeout, clock);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        announced = null;
        try
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, online, limited.Token).WaitAsync(limited.Token);
            announced = online;
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "[Cast:{Source}] Reporting the availability failed; it is reported again.", sourceId);
            return false;
        }
    }

    private async Task EmitAsync(bool grew, CancellationToken ct)
    {
        if (latestReceiverJson is null || announced is not true) return;

        try
        {
            if (!discoveredEmitted)
            {
                await host.DeviceEvents.DeviceDiscoveredAsync(BuildDiscovered(), ct);
                discoveredEmitted = true;
            }
            else if (grew)
            {
                try
                {
                    await host.DeviceEvents.DeviceCapabilitiesChangedAsync(sourceId, BuildDescriptor(), ct);
                    LogDescriptorRedeclared(logger, sourceId, seenApps.Count);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogError(ex, "[Cast:{Source}] DeviceCapabilitiesChangedAsync threw", sourceId);
                }
            }

            var canonical = CastStateMapper.Map(Guid.Empty, sourceId, friendlyName,
                latestReceiverJson, latestMediaJson);

            if (canonical is not null)
            {
                LastState = canonical.State;
                ActiveApp = canonical.Source;

                var rawCombined = BuildRawCombined();
                await host.DeviceEvents.DeviceStateChangedAsync(sourceId, canonical, rawCombined, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Cast:{Source}] EmitAsync threw", sourceId);
        }
    }

    private DiscoveredMediaPlayerDevice BuildDiscovered() => new(
        sourceId,
        friendlyName,
        SourceTopic: null,
        State: new DiscoveredEnumFeature("state", "State",
            IsControllable: false, MediaPlayerStateTokens.All),
        Volume: new DiscoveredNumericFeature("volume", "Volume",
            IsControllable: true, MinValue: 0, MaxValue: 100, Step: 1),
        IsMuted: new DiscoveredToggleFeature("isMuted", "Muted",
            IsControllable: true),
        Source: new DiscoveredEnumFeature("source", "Source",
            IsControllable: true,
            AllowedValues: seenApps.Keys.ToArray()),
        Command: new DiscoveredEnumFeature("command", "Command",
            IsControllable: true, MediaPlayerCommandTokens.All),
        MediaTitle: new DiscoveredTextFeature("mediaTitle", "Title",
            IsControllable: false),
        MediaArtist: new DiscoveredTextFeature("mediaArtist", "Artist",
            IsControllable: false),
        Position: new DiscoveredNumericFeature("position", "Position",
            IsControllable: true, MinValue: 0, MaxValue: null, Step: 1),
        Duration: new DiscoveredNumericFeature("duration", "Duration",
            IsControllable: false, MinValue: 0, MaxValue: null));

    private CapabilityAvailabilityDescriptor BuildDescriptor() =>
        CanonicalAvailability.For(DeviceType.MediaPlayer)
            .Enum("mediaplayer.state", controllable: false, MediaPlayerStateTokens.All)
            .Number("mediaplayer.volume", controllable: true, min: 0, max: 100, step: 1)
            .Toggle("mediaplayer.isMuted", controllable: true)
            .OpenEnum("mediaplayer.source", controllable: true, seenApps.Keys.ToArray())
            .Text("mediaplayer.mediaTitle", controllable: false)
            .Text("mediaplayer.mediaArtist", controllable: false)
            .Enum("mediaplayer.command", controllable: true, MediaPlayerCommandTokens.All)
            .Number("mediaplayer.position", controllable: true, min: 0, max: null, step: 1)
            .Number("mediaplayer.duration", controllable: false, min: 0, max: null, step: null)
            .Build();

    public async Task SendTypedCommandAsync(DeviceCommand command, CancellationToken ct)
    {
        var catalog = new CastAppCatalog(
            new Dictionary<string, string>(seenApps, StringComparer.OrdinalIgnoreCase));

        var wire = CastCommandTranslator.Translate(command, catalog, CurrentMediaSessionId(), client.NextRequestId());

        if (wire.Namespace == CastNamespaces.Media)
            await client.SendMediaAsync(wire.Json, ct);
        else
            await client.SendReceiverAsync(wire.Json, ct);
    }

    public Task RequestStatusAsync(CancellationToken ct) =>
        client.SendReceiverAsync("""{"type":"GET_STATUS","requestId":1}""", ct);

    // The receiver status comes from whatever answers on the device's address, so the app list it grows is bounded.
    internal const int MaxSeenApps = 64;
    internal const int MaxAppNameLength = 128;
    internal const int MaxAppIdLength = 64;

    internal int SeenAppCount => seenApps.Count;

    internal bool UpdateSeenApps(string receiverJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(receiverJson);
            if (!TryGetApplications(doc.RootElement, out var apps)) return false;

            var grew = false;
            foreach (var app in apps.EnumerateArray())
                grew |= RecordSeenApp(app);
            return grew;
        }
        catch (JsonException) { return false; }
    }

    private static bool TryGetApplications(JsonElement root, out JsonElement apps)
    {
        apps = default;
        return root.TryGetProperty("status", out var status)
            && status.ValueKind == JsonValueKind.Object
            && status.TryGetProperty("applications", out apps)
            && apps.ValueKind == JsonValueKind.Array;
    }

    private static string? ReadString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private bool RecordSeenApp(JsonElement app)
    {
        if (CastStateMapper.IsIdleScreen(app) || app.ValueKind != JsonValueKind.Object) return false;

        var appId = ReadString(app, "appId");
        var display = ReadString(app, "displayName");
        if (appId is not { Length: > 0 and <= MaxAppIdLength } || display is not { Length: > 0 and <= MaxAppNameLength })
            return false;

        if (seenApps.ContainsKey(display))
        {
            seenApps[display] = appId;
            return false;
        }

        return seenApps.Count < MaxSeenApps && seenApps.TryAdd(display, appId);
    }

    private int? CurrentMediaSessionId()
    {
        if (latestMediaJson is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(latestMediaJson);
            if (doc.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.Array
                && status.GetArrayLength() > 0
                && status[0].TryGetProperty("mediaSessionId", out var msid)
                && msid.ValueKind == JsonValueKind.Number
                && msid.TryGetInt32(out var id))
                return id;
        }
        catch (JsonException) { }
        return null;
    }

    private string BuildRawCombined()
    {
        var obj = new JsonObject
        {
            ["receiver"] = latestReceiverJson is not null ? JsonNode.Parse(latestReceiverJson) : null,
            ["media"] = latestMediaJson is not null ? JsonNode.Parse(latestMediaJson) : null,
        };
        return obj.ToJsonString();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        if (fenceCts is not null)
        {
            await fenceCts.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            fenceCts.Dispose();
        }

        await client.DisposeAsync();

        if (lease is not null)
            await lease.DisposeAsync();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Cast:{Source}] Descriptor re-declared; mediaplayer.source now has {Count} options.")]
    private static partial void LogDescriptorRedeclared(ILogger logger, string source, int count);
}
