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
    internal static readonly TimeSpan LeaseProbeTimeout = TimeSpan.FromSeconds(3);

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
    private readonly Action<SonosMove> onMoved;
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
    private SonosMove? reportedMove;

    internal TimeSpan FenceInterval { get; set; } = TimeSpan.FromSeconds(30);

    public string Uid => description.Uid;
    public SonosSpeakerDescription Description => description;
    public bool Online => online;
    public string? Problem => online ? null : problem;
    public string? LastState { get; private set; }

    public SonosSpeaker(
        SonosSpeakerDescription description, SonosSoapClient soap, IPluginHostServices host, IPluginConnectionLease? lease,
        ILogger logger, TimeProvider timeProvider, Func<string, string?> modelOf, Func<SonosSpeaker, Task> onLeaseLost, Action<SonosMove> onMoved)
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
        for (var index = 0; index < steps.Count; index++)
        {
            var (target, uid) = steps[index].Target == SonosTarget.Coordinator
                ? (view.CoordinatorUrl, view.Group.CoordinatorUid)
                : (description.BaseUrl, description.Uid);
            if (index > 0) await EnsureStillAnswersAsync(uid, target, index, steps.Count, ct);
            await SendCountedStepAsync(steps[index], target, index, steps.Count, ct);
        }

        await PollOnceAsync(forceFavorites: false, ct);
    }

    private async Task EnsureStillAnswersAsync(string uid, Uri target, int sent, int total, CancellationToken ct)
    {
        try
        {
            await EnsureAnswersAsync(uid, target, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException or SonosMovedException)
        {
            throw new InvalidOperationException(
                $"The command to '{description.RoomName}' stopped after {sent} of {total} steps: {SonosFailure.Describe(ex)}.", ex);
        }
    }

    private async Task SendCountedStepAsync(SonosStep step, Uri target, int sent, int total, CancellationToken ct)
    {
        try
        {
            await SendStepAsync(step, target, ct);
        }
        catch (Exception ex) when (sent > 0 && ex is InvalidOperationException or SonosUpnpException)
        {
            throw new InvalidOperationException(
                $"The command to '{description.RoomName}' stopped after {sent} of {total} steps: {ex.Message}", ex);
        }
    }

    private async Task SendStepAsync(SonosStep step, Uri target, CancellationToken ct)
    {
        try
        {
            var timeout = step.WaitsForMusicService ? SonosSoapClient.MusicServiceTimeout : SonosSoapClient.RequestTimeout;
            await soap.InvokeAsync(target, step.Service, step.Action, timeout, ct, step.Args.ToArray());
        }
        catch (SonosUpnpException ex) when (step.Intent != SonosIntent.Setup && SonosCommandPlan.IsTransitionError(ex.ErrorCode))
        {
            await EnsureAlreadyThereAsync(step, target, ex, ct);
            LogTransitionRefused(logger, description.Uid, step.Action, ex.ErrorCode);
        }
    }

    private async Task EnsureAlreadyThereAsync(SonosStep step, Uri coordinator, SonosUpnpException refusal, CancellationToken ct)
    {
        if (SonosCommandPlan.HasEndState(step.Intent)
            && SonosCommandPlan.IsAlreadyThere(step.Intent, await ReadTransportStateAfterRefusalAsync(step, coordinator, ct)))
            return;

        throw new InvalidOperationException(
            $"'{description.RoomName}' {SonosCommandPlan.Refused(step)} (UPnP error {refusal.ErrorCode}).", refusal);
    }

    private async Task<string?> ReadTransportStateAfterRefusalAsync(SonosStep step, Uri coordinator, CancellationToken ct)
    {
        try
        {
            var transport = await soap.InvokeAsync(coordinator, SonosService.AvTransport, "GetTransportInfo", ct, (InstanceId, "0"));
            return transport.Value("CurrentTransportState");
        }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException or InvalidDataException or SonosUpnpException)
        {
            throw new InvalidOperationException(
                $"'{description.RoomName}' refused {step.Action}, and its state could not be read to see whether it was already done: {SonosFailure.Describe(ex)}.", ex);
        }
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
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException or InvalidDataException or SonosUpnpException or SonosMovedException)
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
        catch (Exception ex) when (!ct.IsCancellationRequested && !released.IsCancellationRequested)
        {
            problem = SonosFailure.Describe(ex);
            if (announcedOnline is false)
            {
                LogStillOffline(logger, ex, description.Uid);
                return;
            }

            await MarkOfflineAsync(ex, ct);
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
        await EnsureAnswersAsync(description.Uid, description.BaseUrl, ct);
        var reply = await soap.InvokeAsync(description.BaseUrl, SonosService.ZoneGroupTopology, "GetZoneGroupState", ct);
        var topology = SonosTopology.TryParse(reply.Value("ZoneGroupState"))
            ?? throw new InvalidDataException("The speaker returned no zone group state.");
        var group = topology.GroupOf(description.Uid)
            ?? throw new InvalidDataException("The speaker is not part of the zone group state it returned.");
        var self = group.Members.First(m => m.Uid == description.Uid);
        if (self.Invisible)
            throw new InvalidDataException("The speaker is bonded to another speaker and is no longer a room of its own.");

        if (group.CoordinatorUid == description.Uid) return new GroupView(self, group, description.BaseUrl);

        var coordinatorUrl = LocateCoordinator(group);
        await EnsureAnswersAsync(group.CoordinatorUid, coordinatorUrl, ct);
        return new GroupView(self, group, coordinatorUrl);
    }

    private static Uri LocateCoordinator(SonosZoneGroup group)
    {
        if (group.Coordinator is not { } coordinator)
            throw new InvalidDataException("The zone group state does not say where the group coordinator is.");
        return coordinator.Address.BaseUrl ?? throw new InvalidDataException(
            $"The group coordinator is reported at an address the plugin does not use: {coordinator.Address.Problem}.");
    }

    private async Task EnsureAnswersAsync(string uid, Uri address, CancellationToken ct)
    {
        var url = SonosDiscovery.DescriptionOf(address);
        var answering = SonosSpeakerDescription.TryParse(await soap.GetStringAsync(url, ct), url);
        if (answering?.Uid == uid)
        {
            if (reportedMove?.Uid == uid) reportedMove = null;
            return;
        }

        var move = new SonosMove(uid, address, answering is null ? null : await AskWhereAsync(uid, address, ct));
        if (Interlocked.Exchange(ref reportedMove, move) != move) onMoved(move);
        throw new SonosMovedException(uid == description.Uid
            ? $"another device answers at the address of '{description.RoomName}'"
            : $"another device answers at the address of the group coordinator of '{description.RoomName}'");
    }

    private async Task<Uri?> AskWhereAsync(string uid, Uri address, CancellationToken ct)
    {
        try
        {
            var reply = await soap.InvokeAsync(address, SonosService.ZoneGroupTopology, "GetZoneGroupState", ct);
            var reported = SonosTopology.TryParse(reply.Value("ZoneGroupState"))?.GroupOf(uid)?.Members.First(m => m.Uid == uid).Address.BaseUrl;
            return reported == address ? null : reported;
        }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException or InvalidDataException or SonosUpnpException)
        {
            LogWhereaboutsUnknown(logger, ex, uid);
            return null;
        }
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
        online = true;
        if (announcedOnline is not true && await ProbeLeaseAsync(ct) is not true) return;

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
        }
        await host.DeviceEvents.DeviceStateChangedAsync(description.Uid, canonical, null, ct);
    }

    private async Task MarkOfflineAsync(Exception cause, CancellationToken ct)
    {
        online = false;
        if (await ProbeLeaseAsync(ct) is not true)
        {
            LogNotReported(logger, cause, description.Uid);
            return;
        }

        logger.LogWarning(cause, "[sonos:{Uid}] poll failed; marking offline", description.Uid);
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
                if (await ProbeLeaseAsync(ct) is not false) continue;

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

    private async Task<bool?> ProbeLeaseAsync(CancellationToken ct)
    {
        if (lease is null) return true;
        using var limit = new CancellationTokenSource(LeaseProbeTimeout, timeProvider);
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            return await lease.IsStillOwnedAsync(probe.Token).WaitAsync(probe.Token);
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[sonos:{Uid}] ownership probe did not answer within {Seconds} s.", description.Uid, LeaseProbeTimeout.TotalSeconds);
            return null;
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

    [LoggerMessage(Level = LogLevel.Debug, Message = "[sonos] the device that answers in place of speaker {Uid} did not say where that speaker is.")]
    private static partial void LogWhereaboutsUnknown(ILogger logger, Exception exception, string uid);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[sonos:{Uid}] released while it was being polled; nothing is published.")]
    private static partial void LogReleasedWhilePolling(ILogger logger, string uid);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[sonos:{Uid}] poll failed; not reported, because the lease is not confirmed")]
    private static partial void LogNotReported(ILogger logger, Exception exception, string uid);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[sonos:{Uid}] poll failed; still offline")]
    private static partial void LogStillOffline(ILogger logger, Exception exception, string uid);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[sonos:{Uid}] {Action} was refused (UPnP error {Code}), but the speaker is already in that state.")]
    private static partial void LogTransitionRefused(ILogger logger, string uid, string action, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[sonos:{Uid}] the speaker refused to list the Sonos favourites (UPnP error {Code}); keeping the last list.")]
    private static partial void LogFavoritesRefused(ILogger logger, string uid, string code);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[sonos:{Uid}] battery status could not be read; trying again on the next poll.")]
    private static partial void LogBatteryReadFailed(ILogger logger, Exception exception, string uid);
}
