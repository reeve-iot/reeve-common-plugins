using System.Globalization;
using System.Net.Http;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.Building;

namespace Reeve.Plugins.Sonos;

internal sealed partial class SonosSpeaker : IAsyncDisposable
{
    private const string InstanceId = "InstanceID";
    private const string SourceKey = "mediaplayer.source";

    internal static readonly TimeSpan FavoritesInterval = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan BatteryInterval = TimeSpan.FromMinutes(15);

    private static readonly string[] ReportedStates =
    [
        MediaPlayerStateTokens.Idle, MediaPlayerStateTokens.Playing, MediaPlayerStateTokens.Paused, MediaPlayerStateTokens.Buffering,
    ];

    private readonly SonosSpeakerDescription description;
    private readonly SonosSoapClient soap;
    private readonly IPluginHostServices host;
    private readonly IPluginConnectionLease? lease;
    private readonly ILogger logger;
    private readonly TimeProvider timeProvider;
    private readonly Func<string, string?> modelOf;
    private readonly Func<SonosSpeaker, Task> onLeaseLost;
    private readonly Action<Uri> onMoved;
    private readonly SemaphoreSlim pollGate = new(1, 1);

    private IReadOnlyList<SonosFavorite> favorites = [];
    private DateTimeOffset? favoritesReadAt;
    private SonosBattery? battery;
    private bool batteryUnsupported;
    private DateTimeOffset? batteryReadAt;
    private IReadOnlyList<string>? publishedSources;
    private bool discoveredEmitted;
    private bool? announcedOnline;

    private readonly CancellationTokenSource release = new();
    private readonly CancellationToken released;
    private CancellationTokenSource? loopCts;
    private Task? loopTask;
    private Task? fenceTask;
    private int disposed;
    private volatile bool online;
    private volatile string problem = "it has not been read yet";
    private Uri? movedTo;

    internal TimeSpan FenceInterval { get; set; } = TimeSpan.FromSeconds(30);

    public string Uid => description.Uid;
    public SonosSpeakerDescription Description => description;
    public bool Online => online;
    public string? Problem => online ? null : problem;
    public string? LastState { get; private set; }

    public SonosSpeaker(
        SonosSpeakerDescription description, SonosSoapClient soap, IPluginHostServices host, IPluginConnectionLease? lease,
        ILogger logger, TimeProvider timeProvider, Func<string, string?> modelOf, Func<SonosSpeaker, Task> onLeaseLost, Action<Uri> onMoved)
    {
        this.description = description;
        this.soap = soap;
        this.host = host;
        this.lease = lease;
        this.logger = logger;
        this.timeProvider = timeProvider;
        this.modelOf = modelOf;
        this.onLeaseLost = onLeaseLost;
        this.onMoved = onMoved;
        released = release.Token;
    }

    public async Task SendTypedCommandAsync(DeviceCommand command, CancellationToken ct)
    {
        var view = await PrepareAsync(command, ct);
        var steps = SonosCommandPlan.Build(command, view.Group.CoordinatorUid, InputsOf(view), favorites);
        foreach (var step in steps)
        {
            var target = step.Target == SonosTarget.Coordinator ? view.CoordinatorUrl : description.BaseUrl;
            try
            {
                var timeout = step.WaitsForMusicService ? SonosSoapClient.MusicServiceTimeout : SonosSoapClient.RequestTimeout;
                await soap.InvokeAsync(target, step.Service, step.Action, timeout, ct, step.Args.ToArray());
            }
            catch (SonosUpnpException ex) when (step.IgnoreTransitionErrors && SonosCommandPlan.IsTransitionError(ex.ErrorCode))
            {
                LogTransitionRefused(logger, description.Uid, step.Action, ex.ErrorCode);
            }
        }

        await PollOnceAsync(forceFavorites: false, ct);
    }

    private async Task<GroupView> PrepareAsync(DeviceCommand command, CancellationToken ct)
    {
        try
        {
            var view = await ReadGroupAsync(ct);
            if (command.Values.Any(v => v.Key == SourceKey))
                await RefreshFavoritesAsync(force: true, ct);
            return view;
        }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException or InvalidDataException or SonosUpnpException)
        {
            throw new InvalidOperationException(
                $"The command was not sent to '{description.RoomName}': {SonosFailure.Describe(ex)}. It is safe to send it again.", ex);
        }
    }

    public async Task PollOnceAsync(bool forceFavorites, CancellationToken ct)
    {
        using var held = CancellationTokenSource.CreateLinkedTokenSource(ct, released);
        try
        {
            await pollGate.WaitAsync(held.Token);
            try
            {
                await ReadAndPublishAsync(forceFavorites, held.Token);
            }
            finally
            {
                pollGate.Release();
            }
        }
        catch (Exception) when (released.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            LogReleasedWhilePolling(logger, description.Uid);
        }
    }

    private async Task ReadAndPublishAsync(bool forceFavorites, CancellationToken ct)
    {
        try
        {
            var (reading, sources) = await ReadAsync(forceFavorites, ct);
            await PublishAsync(reading, sources, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            problem = SonosFailure.Describe(ex);
            if (announcedOnline is false)
            {
                LogStillOffline(logger, ex, description.Uid);
                return;
            }

            logger.LogWarning(ex, "[sonos:{Uid}] poll failed; marking offline", description.Uid);
            await MarkOfflineAsync(ct);
        }
    }

    private async Task<(SonosReading Reading, IReadOnlyList<string> Sources)> ReadAsync(bool forceFavorites, CancellationToken ct)
    {
        var view = await ReadGroupAsync(ct);

        var volumeReply = await soap.InvokeAsync(description.BaseUrl, SonosService.RenderingControl, "GetVolume", ct,
            (InstanceId, "0"), ("Channel", "Master"));
        int? volume = int.TryParse(volumeReply.Value("CurrentVolume"), NumberStyles.None, CultureInfo.InvariantCulture, out var v)
            && v is >= 0 and <= 100 ? v : null;

        var muteReply = await soap.InvokeAsync(description.BaseUrl, SonosService.RenderingControl, "GetMute", ct,
            (InstanceId, "0"), ("Channel", "Master"));
        bool? muted = muteReply.Value("CurrentMute") switch { "1" => true, "0" => false, _ => null };

        var transport = await soap.InvokeAsync(view.CoordinatorUrl, SonosService.AvTransport, "GetTransportInfo", ct, (InstanceId, "0"));
        var position = await soap.InvokeAsync(view.CoordinatorUrl, SonosService.AvTransport, "GetPositionInfo", ct, (InstanceId, "0"));
        var settings = await soap.InvokeAsync(view.CoordinatorUrl, SonosService.AvTransport, "GetTransportSettings", ct, (InstanceId, "0"));

        await RefreshFavoritesAsync(forceFavorites, ct);
        await RefreshBatteryAsync(ct);

        var members = view.Group.VisibleMembersCoordinatorFirst();
        var reading = new SonosReading(
            view.Self.ZoneName.Length > 0 ? view.Self.ZoneName : description.RoomName,
            volume, muted,
            transport.Value("CurrentTransportState"),
            SonosTrack.FromPositionInfo(position),
            settings.Value("PlayMode"),
            view.Group.Coordinator?.ZoneName ?? "",
            members.Select(m => m.ZoneName).ToList(),
            battery);
        return (reading, SonosCanonicalMaps.SourceList(CoordinatorModel(view), favorites));
    }

    private sealed record GroupView(SonosZoneMember Self, SonosZoneGroup Group, Uri CoordinatorUrl);

    private async Task<GroupView> ReadGroupAsync(CancellationToken ct)
    {
        var reply = await soap.InvokeAsync(description.BaseUrl, SonosService.ZoneGroupTopology, "GetZoneGroupState", ct);
        var topology = SonosTopology.TryParse(reply.Value("ZoneGroupState"))
            ?? throw new InvalidDataException("The speaker returned no zone group state.");
        var group = topology.GroupOf(description.Uid)
            ?? throw new InvalidDataException("The speaker is not part of the zone group state it returned.");
        var self = group.Members.First(m => m.Uid == description.Uid);
        if (self.Invisible)
            throw new InvalidDataException("The speaker is bonded to another speaker and is no longer a room of its own.");

        EnsureStillHere(topology, self);
        return new GroupView(self, group, self.Uid == group.CoordinatorUid ? description.BaseUrl : LocateCoordinator(topology, group));
    }

    private void EnsureStillHere(SonosTopology topology, SonosZoneMember self)
    {
        if (self.Address.BaseUrl is not { } reported)
            throw new InvalidDataException($"The speaker reports itself at an address the plugin does not use: {self.Address.Problem}.");

        if (reported != description.BaseUrl)
        {
            if (Interlocked.Exchange(ref movedTo, reported) != reported) onMoved(reported);
            throw new SonosMovedException(
                $"The speaker '{description.RoomName}' has moved to another address. Nothing was sent; the plugin is reconnecting it.");
        }

        if (topology.IsShared(reported))
            throw new SonosMovedException(
                $"The household places another speaker at the address of '{description.RoomName}'. Nothing was sent, because either could answer.");
    }

    private static Uri LocateCoordinator(SonosTopology topology, SonosZoneGroup group)
    {
        if (group.Coordinator is not { } coordinator)
            throw new InvalidDataException("The zone group state does not say where the group coordinator is.");
        if (coordinator.Address.BaseUrl is not { } url)
            throw new InvalidDataException(
                $"The group coordinator is reported at an address the plugin does not use: {coordinator.Address.Problem}.");
        if (topology.IsShared(url))
            throw new SonosMovedException("The household places another speaker at the address of the group coordinator. Nothing was sent.");
        return url;
    }

    private string? CoordinatorModel(GroupView view) =>
        view.Group.CoordinatorUid == description.Uid ? description.ModelName : modelOf(view.Group.CoordinatorUid);

    private IReadOnlyList<string> InputsOf(GroupView view) => SonosCanonicalMaps.InputsOf(CoordinatorModel(view));

    private async Task RefreshFavoritesAsync(bool force, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        if (!force && favoritesReadAt is { } readAt && now - readAt < FavoritesInterval) return;

        try
        {
            var reply = await soap.InvokeAsync(description.BaseUrl, SonosService.ContentDirectory, "Browse", ct,
                ("ObjectID", SonosFavorite.FavoritesObjectId), ("BrowseFlag", "BrowseDirectChildren"), ("Filter", "*"),
                ("StartingIndex", "0"),
                ("RequestedCount", SonosFavorite.MaxFavorites.ToString(CultureInfo.InvariantCulture)), ("SortCriteria", ""));
            favorites = SonosFavorite.Parse(reply.Value("Result"));
            favoritesReadAt = now;
        }
        catch (SonosUpnpException ex)
        {
            LogFavoritesRefused(logger, description.Uid, ex.ErrorCode);
            favoritesReadAt = now;
        }
    }

    private async Task RefreshBatteryAsync(CancellationToken ct)
    {
        if (batteryUnsupported) return;
        var now = timeProvider.GetUtcNow();
        if (batteryReadAt is { } readAt && now - readAt < BatteryInterval) return;

        try
        {
            using var response = await soap.GetAsync(new Uri(description.BaseUrl, SonosBattery.StatusPath), ct);
            var parsed = response.IsSuccessStatusCode ? SonosBattery.TryParse(await response.Content.ReadAsStringAsync(ct)) : null;
            if (parsed is null && battery is null)
            {
                batteryUnsupported = true;
                return;
            }

            battery = parsed ?? battery;
            batteryReadAt = now;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException)
        {
            LogBatteryReadFailed(logger, ex, description.Uid);
        }
    }

    private async Task PublishAsync(SonosReading reading, IReadOnlyList<string> sources, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!discoveredEmitted)
        {
            await host.DeviceEvents.DeviceDiscoveredAsync(BuildDiscovered(reading.ZoneName, sources), ct);
            discoveredEmitted = true;
        }

        if (publishedSources is null || !publishedSources.SequenceEqual(sources))
        {
            await host.DeviceEvents.DeviceCapabilitiesChangedAsync(description.Uid, BuildDescriptor(sources), ct);
            publishedSources = sources;
        }

        var canonical = SonosStateMapper.Map(description.Uid, reading);
        LastState = canonical.State;
        if (announcedOnline is not true)
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(description.Uid, true, ct);
            announcedOnline = true;
            online = true;
        }
        await host.DeviceEvents.DeviceStateChangedAsync(description.Uid, canonical, null, ct);
    }

    private async Task MarkOfflineAsync(CancellationToken ct)
    {
        online = false;
        try
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(description.Uid, false, ct);
            announcedOnline = false;
        }
        catch (Exception inner) when (inner is not OperationCanceledException || !ct.IsCancellationRequested)
        { logger.LogWarning(inner, "[sonos:{Uid}] failed to emit offline availability", description.Uid); }
    }

    private DiscoveredMediaPlayerDevice BuildDiscovered(string zoneName, IReadOnlyList<string> sources) => new(
        description.Uid,
        zoneName,
        SourceTopic: null,
        State: new DiscoveredEnumFeature("state", "State", IsControllable: false, ReportedStates),
        Volume: new DiscoveredNumericFeature("volume", "Volume", IsControllable: true, MinValue: 0, MaxValue: 100, Step: 1),
        IsMuted: new DiscoveredToggleFeature("isMuted", "Muted", IsControllable: true),
        Source: new DiscoveredEnumFeature("source", "Source", IsControllable: sources.Count > 0, sources),
        Command: new DiscoveredEnumFeature("command", "Command", IsControllable: true, MediaPlayerCommandTokens.All),
        MediaTitle: new DiscoveredTextFeature("mediaTitle", "Title", IsControllable: false),
        MediaArtist: new DiscoveredTextFeature("mediaArtist", "Artist", IsControllable: false),
        Position: new DiscoveredNumericFeature("position", "Position", IsControllable: true, MinValue: 0, MaxValue: null, Step: 1),
        Duration: new DiscoveredNumericFeature("duration", "Duration", IsControllable: false, MinValue: 0, MaxValue: null));

    private static CapabilityAvailabilityDescriptor BuildDescriptor(IReadOnlyList<string> sources) =>
        CanonicalAvailability.For(DeviceType.MediaPlayer)
            .Enum("mediaplayer.state", controllable: false, ReportedStates)
            .Number("mediaplayer.volume", controllable: true, min: 0, max: 100, step: 1)
            .Toggle("mediaplayer.isMuted", controllable: true)
            .OpenEnum(SourceKey, controllable: sources.Count > 0, sources)
            .Text("mediaplayer.mediaTitle", controllable: false)
            .Text("mediaplayer.mediaArtist", controllable: false)
            .Enum("mediaplayer.command", controllable: true, MediaPlayerCommandTokens.All)
            .Number("mediaplayer.position", controllable: true, min: 0, max: null, step: 1)
            .Number("mediaplayer.duration", controllable: false, min: 0, max: null, step: null)
            .Build();

    public Task StartAsync(TimeSpan pollInterval, CancellationToken ct)
    {
        loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct, released);
        var token = loopCts.Token;
        if (lease is not null) fenceTask = Task.Run(() => FenceLoopAsync(token), token);
        loopTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await PollOnceAsync(forceFavorites: false, token);
                    await Task.Delay(pollInterval, timeProvider, token);
                }
                catch (OperationCanceledException) { break; }
            }
        }, token);
        return loopTask;
    }

    private async Task FenceLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(FenceInterval, timeProvider, ct);
                if (await StillOwnedAsync(ct)) continue;

                logger.LogWarning("[sonos:{Uid}] ownership lease lost; releasing the speaker so a peer can take it.", description.Uid);
                _ = Task.Run(async () =>
                {
                    try { await onLeaseLost(this); }
                    catch (Exception ex) { logger.LogWarning(ex, "[sonos:{Uid}] release after lease loss failed", description.Uid); }
                }, CancellationToken.None);
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool> StillOwnedAsync(CancellationToken ct)
    {
        try
        {
            return await lease!.IsStillOwnedAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[sonos:{Uid}] ownership probe failed; treating the lease as lost.", description.Uid);
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;

        await release.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (loopTask is not null)
            await loopTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (fenceTask is not null)
            await fenceTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        await pollGate.WaitAsync(CancellationToken.None);
        await ReleaseLeaseAsync();
        loopCts?.Dispose();
        release.Dispose();
    }

    private async Task ReleaseLeaseAsync()
    {
        if (lease is null) return;
        try { await lease.DisposeAsync(); }
        catch (Exception ex)
        { logger.LogWarning(ex, "[sonos:{Uid}] releasing the ownership lease failed; a peer can take the speaker once it expires.", description.Uid); }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[sonos:{Uid}] released while it was being polled; nothing is published.")]
    private static partial void LogReleasedWhilePolling(ILogger logger, string uid);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[sonos:{Uid}] poll failed; still offline")]
    private static partial void LogStillOffline(ILogger logger, Exception exception, string uid);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[sonos:{Uid}] {Action} was not possible in the current transport state (UPnP error {Code}); ignored.")]
    private static partial void LogTransitionRefused(ILogger logger, string uid, string action, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[sonos:{Uid}] the speaker refused to list the Sonos favourites (UPnP error {Code}); keeping the last list.")]
    private static partial void LogFavoritesRefused(ILogger logger, string uid, string code);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[sonos:{Uid}] battery status could not be read; trying again on the next poll.")]
    private static partial void LogBatteryReadFailed(ILogger logger, Exception exception, string uid);
}
