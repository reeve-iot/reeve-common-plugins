using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Plugins.HomeConnect.Devices;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect;

public sealed partial class HomeConnectPlugin
{
    internal const int RereadsPerHour = 8;

    internal static readonly TimeSpan ResyncRereadAfter = TimeSpan.FromMinutes(15);

    private const int InboxCapacity = 4096;

    private static readonly TimeSpan CountdownInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RereadWindow = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, ApplianceSnapshot> _appliances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _declared = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _reportedOnline = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _countedDown = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DateTimeOffset>> _rereads = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rereadLater = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Appliance, string Program), ImmutableDictionary<string, ApplianceItem>> _programOptions = [];
    private DateTimeOffset? _connectedSince;
    private DateTimeOffset _lastFullRead;
    private volatile ChannelWriter<Inbound>? _inbox;

    private abstract record Inbound;

    private sealed record Received(StreamEvent Message) : Inbound;

    private sealed record Tick : Inbound;

    private sealed record Resync(TaskCompletionSource Done) : Inbound;

    private async Task ServeAsync(IPluginConnectionLease? lease, CancellationToken held)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(held);
        var live = session.Token;
        await _tokens!.ReloadAsync(live).ConfigureAwait(false);
        using var events = await _api!.OpenEventsAsync(live).ConfigureAwait(false);
        await _host.IssueRegistry.ClearIssueAsync(SignInIssue, live).ConfigureAwait(false);
        await using var stream = await events.Content.ReadAsStreamAsync(live).ConfigureAwait(false);
        var inbox = Channel.CreateBounded<Inbound>(new BoundedChannelOptions(InboxCapacity) { SingleReader = true });
        List<Task> workers = [ReceiveAsync(stream, inbox.Writer, live), TickAsync(lease, inbox.Writer, live), WorkAsync(inbox, live)];
        try
        {
            await (await Task.WhenAny(workers).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            _inbox = null;
            inbox.Writer.TryComplete();
            await session.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            while (inbox.Reader.TryRead(out var pending))
            {
                (pending as Resync)?.Done.TrySetException(ResyncInterrupted());
            }
        }
    }

    private async Task ReceiveAsync(Stream stream, ChannelWriter<Inbound> inbox, CancellationToken live)
    {
        await foreach (var message in HomeConnectEventStream.ReadAsync(stream, _clock, live).ConfigureAwait(false))
        {
            await inbox.WriteAsync(new Received(message), live).ConfigureAwait(false);
        }
    }

    private async Task TickAsync(IPluginConnectionLease? lease, ChannelWriter<Inbound> inbox, CancellationToken live)
    {
        using var timer = new PeriodicTimer(TickInterval, _clock);
        while (await timer.WaitForNextTickAsync(live).ConfigureAwait(false))
        {
            if (!await IsStillHeldAsync(lease, live).ConfigureAwait(false))
            {
                throw new LeaseLostException();
            }

            inbox.TryWrite(new Tick());
        }
    }

    private async Task WorkAsync(Channel<Inbound> inbox, CancellationToken live)
    {
        await ReadEverythingAsync(live).ConfigureAwait(false);
        _connectedSince = _clock.GetUtcNow();
        _link = new Link(LinkStatus.Connected, null);
        _inbox = inbox.Writer;
        await foreach (var inbound in inbox.Reader.ReadAllAsync(live).ConfigureAwait(false))
        {
            switch (inbound)
            {
                case Received received:
                    await ApplyAsync(received.Message, live).ConfigureAwait(false);
                    break;
                case Tick:
                    await OnTickAsync(live).ConfigureAwait(false);
                    break;
                case Resync resync:
                    await ResyncAsync(resync, live).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task ReadEverythingAsync(CancellationToken live)
    {
        var listed = HomeConnectJson.List(
                await _api!.ReadAsync(HomeConnectRoute.Appliances, live).ConfigureAwait(false), "homeappliances")
            .Select(ApplianceInfo.Read).OfType<ApplianceInfo>().ToList();
        foreach (var gone in _appliances.Keys.Except(listed.Select(info => info.Id), StringComparer.Ordinal).ToList())
        {
            if (_appliances.TryRemove(gone, out var snapshot))
            {
                await PublishAsync(snapshot with { Online = false }, live).ConfigureAwait(false);
            }
        }

        foreach (var info in listed)
        {
            await ReadApplianceAsync(info, live).ConfigureAwait(false);
        }

        _lastFullRead = _clock.GetUtcNow();
    }

    private async Task ReadApplianceAsync(ApplianceInfo info, CancellationToken live)
    {
        var known = _appliances.GetValueOrDefault(info.Id) ?? new ApplianceSnapshot(info);
        known = known with { Info = info, Online = info.Connected };
        if (info.Connected)
        {
            try
            {
                known = await ReadPartsAsync(known.WithoutProgramState(), live).ConfigureAwait(false);
            }
            catch (HomeConnectException ex) when (ex.ApplianceIsOffline)
            {
                known = known with { Online = false };
            }
        }

        await StoreAsync(known, live).ConfigureAwait(false);
    }

    private async Task<ApplianceSnapshot> ReadPartsAsync(ApplianceSnapshot snapshot, CancellationToken live)
    {
        snapshot = snapshot.WithSettings(await ReadItemsAsync(snapshot, "/settings", "settings", live).ConfigureAwait(false));
        snapshot = await CompleteSettingsAsync(snapshot, live).ConfigureAwait(false);
        snapshot = snapshot.WithStatus(await ReadItemsAsync(snapshot, "/status", "status", live).ConfigureAwait(false));
        if (snapshot.Status.GetValueOrDefault(ApplianceKeys.CavityTemperature) is { Unit: null }
            && await ReadItemAsync(snapshot, $"/status/{ApplianceKeys.CavityTemperature}", live).ConfigureAwait(false) is { } cavity)
        {
            snapshot = snapshot.WithStatus([cavity]);
        }

        if (ApplianceKeys.TypesWithPrograms.Contains(snapshot.Info.Type)
            && await TryReadAsync(snapshot, "/programs", live).ConfigureAwait(false) is { } programs)
        {
            snapshot = WithPrograms(snapshot, programs);
            snapshot = await WithProgramOptionsAsync(snapshot, live).ConfigureAwait(false);
        }

        if (await TryReadAsync(snapshot, "/commands", live).ConfigureAwait(false) is { } commands)
        {
            snapshot = snapshot with
            {
                Commands = HomeConnectJson.List(commands, "commands")
                    .Select(command => HomeConnectJson.Member(command, "key").Text()).OfType<string>()
                    .ToImmutableHashSet(StringComparer.Ordinal),
            };
        }

        return snapshot with { IsRead = true };
    }

    private async Task<ApplianceSnapshot> CompleteSettingsAsync(ApplianceSnapshot snapshot, CancellationToken live)
    {
        var limited = ApplianceTemperatures.Zones.Select(zone => zone.SettingKey).Prepend(ApplianceKeys.PowerState);
        foreach (var key in limited)
        {
            if (snapshot.Settings.GetValueOrDefault(key) is not { Limits: null } setting)
            {
                continue;
            }

            var complete = await ReadItemAsync(snapshot, $"/settings/{key}", live).ConfigureAwait(false) ?? setting;
            snapshot = snapshot.WithSettings([complete with { Limits = complete.Limits ?? ItemLimits.Unknown }]);
        }

        return snapshot;
    }

    private ApplianceSnapshot WithPrograms(ApplianceSnapshot snapshot, JsonElement programs)
    {
        var items = new List<ApplianceItem>();
        JsonElement? current = null;
        foreach (var (name, key) in new[] { ("selected", ApplianceKeys.SelectedProgram), ("active", ApplianceKeys.ActiveProgram) })
        {
            if (HomeConnectJson.Member(programs, name) is { } program
                && HomeConnectJson.Member(program, "key") is { ValueKind: JsonValueKind.String } value)
            {
                items.Add(new ApplianceItem(key, value, null, null, null));
                current = program;
            }
        }

        if (current is { } running)
        {
            items.AddRange(HomeConnectJson.List(running, "options").Select(ApplianceItem.Read).OfType<ApplianceItem>());
        }

        return snapshot.WithEvents(items, _clock.GetUtcNow()) with
        {
            Programs =
            [
                .. HomeConnectJson.List(programs, "programs")
                    .Select(program => (Key: HomeConnectJson.Member(program, "key").Text(), Limits: HomeConnectJson.Member(program, "constraints")))
                    .Where(program => program.Key is not null)
                    .Select(program => new ProgramEntry(
                        program.Key!, program.Limits is { } limits ? HomeConnectJson.Member(limits, "execution").Text() : null)),
            ],
        };
    }

    private async Task<ApplianceSnapshot> WithProgramOptionsAsync(ApplianceSnapshot snapshot, CancellationToken live)
    {
        if (!ApplianceClimate.Is(snapshot) || snapshot.CurrentProgram is not { } program || !ApplianceKeys.IsKey(program))
        {
            return snapshot;
        }

        if (!_programOptions.TryGetValue((snapshot.Info.Id, program), out var options))
        {
            var definition = await TryReadAsync(snapshot, $"/programs/available/{program}", live).ConfigureAwait(false);
            options = (definition is { } found ? HomeConnectJson.List(found, "options") : [])
                .Select(ApplianceItem.Read).OfType<ApplianceItem>().DistinctBy(option => option.Key)
                .ToImmutableDictionary(option => option.Key, StringComparer.Ordinal);
            _programOptions[(snapshot.Info.Id, program)] = options;
        }

        return snapshot with { Options = options };
    }

    private async Task<IReadOnlyList<ApplianceItem>> ReadItemsAsync(
        ApplianceSnapshot snapshot, string resource, string list, CancellationToken live)
        => await TryReadAsync(snapshot, resource, live).ConfigureAwait(false) is { } answer
            ? HomeConnectJson.List(answer, list).Select(ApplianceItem.Read).OfType<ApplianceItem>().ToList()
            : [];

    private async Task<ApplianceItem?> ReadItemAsync(ApplianceSnapshot snapshot, string resource, CancellationToken live)
        => await TryReadAsync(snapshot, resource, live).ConfigureAwait(false) is { } answer ? ApplianceItem.Read(answer) : null;

    private async Task<JsonElement?> TryReadAsync(ApplianceSnapshot snapshot, string resource, CancellationToken live)
    {
        try
        {
            return await _api!.ReadAsync(HomeConnectRoute.Of(snapshot.Info.Id, resource), live).ConfigureAwait(false);
        }
        catch (HomeConnectException ex) when (ex is { Failure: HomeConnectFailure.Refused, ApplianceIsOffline: false })
        {
            LogPartRefused(_logger, snapshot.Info.Name, resource, ex.Message);
            return null;
        }
    }

    private async Task ApplyAsync(StreamEvent message, CancellationToken live)
    {
        var known = _appliances.GetValueOrDefault(message.ApplianceId);
        switch (message.Kind)
        {
            case StreamEventKind.Depaired:
                await RemoveAsync(message.ApplianceId, known, live).ConfigureAwait(false);
                return;
            case StreamEventKind.Disconnected when known is not null:
                await StoreAsync(known with { Online = false }, live).ConfigureAwait(false);
                return;
            case StreamEventKind.Disconnected:
                return;
            case StreamEventKind.Connected or StreamEventKind.Paired:
                await RereadAsync(message.ApplianceId, live).ConfigureAwait(false);
                return;
        }

        if (known is not { IsRead: true })
        {
            await RereadAsync(message.ApplianceId, live).ConfigureAwait(false);
            return;
        }

        var programBefore = known.CurrentProgram;
        var changed = ApplianceEvents.Apply(known with { Online = true }, message, _clock.GetUtcNow());
        if (changed.CurrentProgram != programBefore)
        {
            changed = await WithProgramOptionsAsync(changed, live).ConfigureAwait(false);
        }

        await StoreAsync(changed, live).ConfigureAwait(false);
    }

    private async Task RereadAsync(string applianceId, CancellationToken live)
    {
        var now = _clock.GetUtcNow();
        if (!_rereads.TryGetValue(applianceId, out var recent))
        {
            _rereads[applianceId] = recent = [];
        }

        recent.RemoveAll(read => now - read >= RereadWindow);
        if (recent.Count >= RereadsPerHour)
        {
            if (_rereadLater.Add(applianceId))
            {
                LogUnstable(_logger, _appliances.GetValueOrDefault(applianceId)?.Info.Name ?? "An appliance", RereadsPerHour);
            }

            if (_appliances.GetValueOrDefault(applianceId) is { IsRead: true } known)
            {
                await StoreAsync(known with { Online = true }, live).ConfigureAwait(false);
            }

            return;
        }

        recent.Add(now);
        _rereadLater.Remove(applianceId);
        try
        {
            if (ApplianceInfo.Read(await _api!.ReadAsync(HomeConnectRoute.Of(applianceId), live).ConfigureAwait(false)) is { } info)
            {
                await ReadApplianceAsync(info, live).ConfigureAwait(false);
            }
        }
        catch (HomeConnectException ex) when (ex.Failure == HomeConnectFailure.Refused)
        {
            LogPartRefused(_logger, applianceId, "", ex.Message);
        }
    }

    private async Task RemoveAsync(string applianceId, ApplianceSnapshot? known, CancellationToken live)
    {
        _rereadLater.Remove(applianceId);
        if (known is null || !_appliances.TryRemove(applianceId, out _))
        {
            return;
        }

        var sources = known.IsRead
            ? ApplianceProjection.Project(known, _clock.GetUtcNow()).Select(device => device.SourceId)
            : [applianceId];
        foreach (var source in sources)
        {
            _declared.Remove(source);
            _reportedOnline.Remove(source);
            await _host.DeviceEvents.DeviceRemovedAsync(source, live).ConfigureAwait(false);
        }
    }

    private async Task OnTickAsync(CancellationToken live)
    {
        await _tokens!.SavePendingAsync(live).ConfigureAwait(false);
        foreach (var applianceId in _rereadLater.ToList())
        {
            if (_clock.GetUtcNow() - _rereads[applianceId][0] >= RereadWindow)
            {
                await RereadAsync(applianceId, live).ConfigureAwait(false);
            }
        }

        var now = _clock.GetUtcNow();
        foreach (var snapshot in _appliances.Values)
        {
            if (snapshot is { Online: true, IsRead: true } && snapshot.CountingRate != 0 && snapshot.RemainingSeconds(now) is not null
                && now - _countedDown.GetValueOrDefault(snapshot.Info.Id) >= CountdownInterval)
            {
                await PublishAsync(snapshot, live).ConfigureAwait(false);
            }
        }
    }

    private async Task StoreAsync(ApplianceSnapshot snapshot, CancellationToken live)
    {
        _appliances[snapshot.Info.Id] = snapshot;
        await PublishAsync(snapshot, live).ConfigureAwait(false);
    }

    private async Task PublishAsync(ApplianceSnapshot snapshot, CancellationToken live)
    {
        var now = _clock.GetUtcNow();
        if (!snapshot.IsRead)
        {
            await ReportOnlineAsync(snapshot.Info.Id, snapshot.Online, live).ConfigureAwait(false);
            return;
        }

        _countedDown[snapshot.Info.Id] = now;
        foreach (var device in ApplianceProjection.Project(snapshot, now))
        {
            var fingerprint = ApplianceProjection.Fingerprint(device.Declared);
            if (_declared.GetValueOrDefault(device.SourceId) != fingerprint)
            {
                await _host.DeviceEvents.DeviceDiscoveredAsync(device.Declared, live).ConfigureAwait(false);
                _declared[device.SourceId] = fingerprint;
            }

            if (snapshot.Online)
            {
                await _host.DeviceEvents.DeviceStateChangedAsync(device.SourceId, device.State, null, live).ConfigureAwait(false);
            }

            await ReportOnlineAsync(device.SourceId, snapshot.Online, live).ConfigureAwait(false);
        }
    }

    private async Task ReportOnlineAsync(string sourceId, bool online, CancellationToken live)
    {
        if (_reportedOnline.TryGetValue(sourceId, out var reported) && reported == online)
        {
            return;
        }

        await _host.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, online, live).ConfigureAwait(false);
        _reportedOnline[sourceId] = online;
    }

    private async Task MarkUnavailableAsync(CancellationToken held)
    {
        foreach (var source in _reportedOnline.Where(reported => reported.Value).Select(reported => reported.Key).ToList())
        {
            await ReportOnlineAsync(source, false, held).ConfigureAwait(false);
        }
    }

    private void ForgetPublished()
    {
        _declared.Clear();
        _reportedOnline.Clear();
    }

    private string ConnectedMessage()
    {
        var appliances = _appliances.Values;
        var unread = appliances.Count(appliance => !appliance.IsRead);
        var message = $"Connected to Home Connect: {appliances.Count} appliance(s), {appliances.Count(appliance => !appliance.Online)} offline.";
        return unread == 0 ? message : $"{message} {unread} appear in Reeve when they first connect.";
    }

    private async Task ResyncAsync(Resync resync, CancellationToken live)
    {
        try
        {
            ForgetPublished();
            if (_clock.GetUtcNow() - _lastFullRead >= ResyncRereadAfter)
            {
                await ReadEverythingAsync(live).ConfigureAwait(false);
            }
            else
            {
                foreach (var snapshot in _appliances.Values)
                {
                    await PublishAsync(snapshot, live).ConfigureAwait(false);
                }
            }

            resync.Done.TrySetResult();
        }
        catch (Exception ex)
        {
            resync.Done.TrySetException(ex is OperationCanceledException ? ResyncInterrupted() : ex);
            throw;
        }
    }

    public async Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        if (_inbox is { } inbox)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await inbox.WriteAsync(new Resync(done), cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                throw ResyncInterrupted();
            }

            await done.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_ownership is { } ownership && _link.Status == LinkStatus.Standby)
        {
            await ownership.TriggerResyncOnHolderAsync(LeaseResource, cancellationToken).ConfigureAwait(false);
            return;
        }

        throw new InvalidOperationException($"There is no connection to Home Connect, so nothing was read again: {GetHealth().Message}");
    }

    private static InvalidOperationException ResyncInterrupted()
        => new("The connection to Home Connect ended during the resync. The appliances are read again when it is back.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Home Connect does not give {Resource} of {Appliance}, so it is left out: {Reason}")]
    private static partial void LogPartRefused(ILogger logger, string appliance, string resource, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Appliance} connected to Home Connect more than {Count} times within an hour. To keep within the request limit it is not read again until the hour is over; changes it reports still arrive.")]
    private static partial void LogUnstable(ILogger logger, string appliance, int count);
}
