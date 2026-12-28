using System.Collections.Concurrent;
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

    private const int PartRetries = 3;

    internal static readonly TimeSpan ResyncRereadAfter = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan OldValuesLast = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan RemoveAfter = TimeSpan.FromHours(6);
    internal static readonly TimeSpan OverdueAfter = TimeSpan.FromMinutes(5);

    private const int InboxCapacity = 4096;

    private static readonly TimeSpan CountdownInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RereadWindow = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, ApplianceSnapshot> _appliances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRead> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _heardFrom = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _declared = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _reportedOnline = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _countedDown = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DateTimeOffset>> _rereads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _left = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _absentSince = new(StringComparer.Ordinal);
    private ApplianceReader? _reader;
    private DateTimeOffset? _listAgainAt;
    private int _absentLists;
    private DateTimeOffset? _connectedSince;
    private DateTimeOffset _lastFullRead;
    private volatile bool _listed;
    private volatile int _waiting;
    private volatile int _overdue;
    private volatile int _absent;
    private volatile ChannelWriter<Inbound>? _inbox;

    private abstract record Inbound;

    private sealed record Received(StreamEvent Message, DateTimeOffset At) : Inbound;

    private sealed record Read(ReadResult Result) : Inbound;

    private sealed record Tick : Inbound;

    private sealed record Resync(TaskCompletionSource Done) : Inbound;

    private async Task ServeAsync(IPluginConnectionLease? lease, CancellationToken held)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(held);
        var live = session.Token;
        await _tokens!.ReloadAsync(live).ConfigureAwait(false);
        await _saved!.LoadAsync(live).ConfigureAwait(false);
        using var events = await _api!.OpenEventsAsync(live).ConfigureAwait(false);
        await _host.IssueRegistry.ClearIssueAsync(SignInIssue, live).ConfigureAwait(false);
        await using var stream = await events.Content.ReadAsStreamAsync(live).ConfigureAwait(false);
        var inbox = Channel.CreateBounded<Inbound>(new BoundedChannelOptions(InboxCapacity) { SingleReader = true });
        _reader = new ApplianceReader(_api, _requests!, _clock, _logger);
        BeginSession();
        List<Task> workers =
        [
            ReceiveAsync(stream, inbox.Writer, live),
            _reader.RunAsync(result => inbox.Writer.WriteAsync(new Read(result), live), live),
            TickAsync(lease, inbox.Writer, live),
            WorkAsync(inbox.Reader, live),
            _saved.KeepSavedAsync(token => IsStillHeldAsync(lease, token), held, live),
        ];
        _inbox = inbox.Writer;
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

    private void BeginSession()
    {
        _pending.Clear();
        _heardFrom.Clear();
        _left.Clear();
        _saved!.DoubtEverything();
        foreach (var appliance in _appliances.Values)
        {
            _appliances[appliance.Info.Id] = _saved.AddTo(appliance);
        }

        ReadEverythingAgain(valuesAreCurrent: false);
        _connectedSince = _clock.GetUtcNow();
        _link = new Link(LinkStatus.Connected, null);
    }

    private void ReadEverythingAgain(bool valuesAreCurrent)
    {
        _listed = false;
        foreach (var appliance in _appliances.Values.Where(appliance => appliance.Online))
        {
            Expect(appliance.Info.Id).ValuesAreCurrent |= valuesAreCurrent;
        }

        CountWaiting();
        _listAgainAt = null;
        _reader!.Queue(new ListJob(ReadsEverything: true));
    }

    private async Task ReceiveAsync(Stream stream, ChannelWriter<Inbound> inbox, CancellationToken live)
    {
        await foreach (var message in HomeConnectEventStream.ReadAsync(stream, _clock, live).ConfigureAwait(false))
        {
            await inbox.WriteAsync(new Received(message, _clock.GetUtcNow()), live).ConfigureAwait(false);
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
            await _tokens!.SavePendingAsync(live).ConfigureAwait(false);
            await _requests!.SaveAsync().ConfigureAwait(false);
            _saved!.SaveAgain();
        }
    }

    private async Task WorkAsync(ChannelReader<Inbound> inbox, CancellationToken live)
    {
        await foreach (var inbound in inbox.ReadAllAsync(live).ConfigureAwait(false))
        {
            switch (inbound)
            {
                case Received received:
                    await OnEventAsync(received.Message, received.At, live).ConfigureAwait(false);
                    break;
                case Read read:
                    await OnReadAsync(read.Result, live).ConfigureAwait(false);
                    break;
                case Tick:
                    await OnTickAsync(live).ConfigureAwait(false);
                    break;
                case Resync resync:
                    await ResyncAsync(resync, live).ConfigureAwait(false);
                    break;
            }

            CountWaiting();
        }
    }

    private void CountWaiting()
    {
        var now = _clock.GetUtcNow();
        _waiting = _pending.Count;
        _overdue = _pending.Values.Count(pending => now - pending.Since >= OverdueAfter);
    }

    private PendingRead Expect(string applianceId)
    {
        if (!_pending.TryGetValue(applianceId, out var pending) || pending.Only is not null)
        {
            Forget(applianceId);
            _pending[applianceId] = pending = new PendingRead(_clock.GetUtcNow());
        }

        return pending;
    }

    private void Forget(string applianceId)
    {
        if (_pending.Remove(applianceId, out var pending))
        {
            pending.Job?.Drop();
        }
    }

    private void QueueRead(string applianceId, PendingRead pending)
    {
        pending.RetryAt = null;
        pending.Job = new ApplianceJob(applianceId, _appliances.GetValueOrDefault(applianceId), _clock.GetUtcNow()) { Only = pending.Only };
        _reader!.Queue(pending.Job);
    }

    private async Task OnReadAsync(ReadResult result, CancellationToken live)
    {
        switch (result)
        {
            case Listed listed:
                await OnListedAsync(listed, live).ConfigureAwait(false);
                break;
            case ListUnread:
                ListAgainLater();
                break;
            case OptionsRead options when _appliances.TryGetValue(options.Job.Known.Info.Id, out var known)
                                          && known.CurrentProgram == options.Job.Program:
                await StoreAsync(known with { Options = options.Options }, live).ConfigureAwait(false);
                break;
            case ApplianceRead read when Awaited(read.Job) is { } pending:
                _pending.Remove(read.Job.ApplianceId);
                RetryRefused(read, pending);
                await StoreReadAsync(pending.Complete(read), read, live).ConfigureAwait(false);
                break;
            case ApplianceOffline offline when Awaited(offline.Job) is not null:
                await GoOfflineAsync(offline.Job.ApplianceId, live).ConfigureAwait(false);
                break;
            case ReadDeferred deferred when Awaited(deferred.Job) is { } pending:
                pending.Job = null;
                pending.RetryAt = _clock.GetUtcNow();
                break;
            case ApplianceUnread unread when Awaited(unread.Job) is { } pending:
                pending.Job = null;
                pending.RetryAt = _clock.GetUtcNow() + ReconnectDelay(++pending.Failures);
                break;
        }
    }

    private void RetryRefused(ApplianceRead read, PendingRead pending)
    {
        var (refused, tries) = (read.Snapshot.Refused, pending.Only is null ? 0 : pending.Failures + 1);
        var isNews = pending.Only is not null || !refused.IsSubsetOf(read.Job.Known?.Refused ?? []);
        if (refused.Count == 0 || !isNews || tries >= PartRetries)
        {
            return;
        }

        _pending[read.Job.ApplianceId] = new PendingRead(pending.Since)
        {
            Only = refused,
            Failures = tries,
            RetryAt = _clock.GetUtcNow() + ReconnectDelay(tries + 1),
            ValuesAreCurrent = true,
        };
    }

    private PendingRead? Awaited(ApplianceJob job)
        => _pending.TryGetValue(job.ApplianceId, out var pending) && ReferenceEquals(pending.Job, job) ? pending : null;

    private async Task StoreReadAsync(ApplianceSnapshot snapshot, ApplianceRead read, CancellationToken live)
    {
        if (_appliances.TryGetValue(snapshot.Info.Id, out var known))
        {
            snapshot = snapshot with { Info = known.Info, Properties = known.Properties.SetItems(snapshot.Properties) };
        }

        snapshot = _saved!.AddTo(snapshot);

        AskForOptions(read.Snapshot, snapshot);
        await StoreAsync(snapshot, live).ConfigureAwait(false);
    }

    private void AskForOptions(ApplianceSnapshot before, ApplianceSnapshot after)
    {
        if (ApplianceClimate.Is(after) && after.CurrentProgram is { } program && program != before.CurrentProgram
            && ApplianceKeys.IsKey(program))
        {
            _reader!.Queue(new OptionsJob(after, program));
        }
    }

    private async Task OnListedAsync(Listed listed, CancellationToken live)
    {
        if (listed.Job.ReadsEverything)
        {
            _lastFullRead = _clock.GetUtcNow();
        }

        var appliances = listed.Appliances
            .Where(info => !_left.TryGetValue(info.Id, out var leftAt) || leftAt < listed.AskedAt).ToList();
        await FollowAbsentAsync(appliances, listed.IsWhole, live).ConfigureAwait(false);
        foreach (var info in appliances)
        {
            var known = _appliances.GetValueOrDefault(info.Id) ?? _saved!.AddTo(new ApplianceSnapshot(info));
            _appliances[info.Id] = known with { Info = info };
            if (!info.Connected && !_heardFrom.Contains(info.Id))
            {
                await GoOfflineAsync(info.Id, live).ConfigureAwait(false);
            }
            else if (listed.Job.ReadsEverything || !known.Online)
            {
                ExpectFrom(info.Id);
            }
        }

        foreach (var (applianceId, pending) in _pending.Where(expected => expected.Value is { Job: null, RetryAt: null }).ToList())
        {
            QueueRead(applianceId, pending);
        }

        CountWaiting();
        _listed = true;
    }

    private async Task FollowAbsentAsync(List<ApplianceInfo> listed, bool listIsWhole, CancellationToken live)
    {
        var now = _clock.GetUtcNow();
        listed.ForEach(info => _absentSince.Remove(info.Id));
        var absent = _appliances.Keys.Union(_saved!.Ids, StringComparer.Ordinal).Except(listed.Select(info => info.Id), StringComparer.Ordinal)
            .Where(applianceId => !_heardFrom.Contains(applianceId)).ToList();
        foreach (var applianceId in absent)
        {
            if (listIsWhole && !_absentSince.TryAdd(applianceId, now) && now - _absentSince[applianceId] >= RemoveAfter)
            {
                await RemoveAsync(applianceId, live).ConfigureAwait(false);
            }
            else
            {
                await GoOfflineAsync(applianceId, live).ConfigureAwait(false);
            }
        }

        _absent = absent.Count(applianceId => _appliances.ContainsKey(applianceId) || _saved.Ids.Contains(applianceId, StringComparer.Ordinal));
        if (_absent > 0)
        {
            ListAgainLater();
        }
        else
        {
            (_listAgainAt, _absentLists) = (null, 0);
        }
    }

    private void ListAgainLater() => _listAgainAt = _clock.GetUtcNow() + ReconnectDelay(_absentLists++);

    private async Task GoOfflineAsync(string applianceId, CancellationToken live)
    {
        Forget(applianceId);
        if (_appliances.TryGetValue(applianceId, out var known))
        {
            await StoreAsync(_saved!.AddTo(known) with { Online = false }, live).ConfigureAwait(false);
        }

        foreach (var source in _saved!.SourcesOf(applianceId))
        {
            await ReportOnlineAsync(source, false, live).ConfigureAwait(false);
        }
    }

    private async Task OnEventAsync(StreamEvent message, DateTimeOffset at, CancellationToken live)
    {
        var applianceId = message.ApplianceId;
        switch (message.Kind)
        {
            case StreamEventKind.Depaired:
                _left[applianceId] = at;
                await RemoveAsync(applianceId, live).ConfigureAwait(false);
                return;
            case StreamEventKind.Disconnected:
                _heardFrom.Remove(applianceId);
                _saved!.Doubt(applianceId);
                await GoOfflineAsync(applianceId, live).ConfigureAwait(false);
                return;
            case StreamEventKind.Connected or StreamEventKind.Paired:
                _left.Remove(applianceId);
                HeardFrom(applianceId);
                ReadAgain(applianceId);
                return;
        }

        if (_left.ContainsKey(applianceId))
        {
            return;
        }

        HeardFrom(applianceId);
        _saved!.Hear(message, at);
        if (_appliances.GetValueOrDefault(applianceId) is not { IsRead: true, Online: true })
        {
            ReadAgain(applianceId);
        }

        _pending.GetValueOrDefault(applianceId)?.Hear(message, at);
        if (_appliances.GetValueOrDefault(applianceId) is { IsRead: true } known)
        {
            var changed = ApplianceEvents.Apply(known, message, at);
            AskForOptions(known, changed);
            await StoreAsync(changed, live).ConfigureAwait(false);
        }
    }

    private void HeardFrom(string applianceId)
    {
        _heardFrom.Add(applianceId);
        _absentSince.Remove(applianceId);
    }

    private PendingRead ExpectFrom(string applianceId)
    {
        var pending = Expect(applianceId);
        if (_appliances.TryGetValue(applianceId, out var known) && !known.Online && !pending.ValuesAreCurrent)
        {
            pending.ValuesAreCurrent = true;
            _appliances[applianceId] = known.WithoutValues();
        }

        return pending;
    }

    private void ReadAgain(string applianceId)
    {
        if (_pending.TryGetValue(applianceId, out var expected) && expected.Only is null)
        {
            return;
        }

        var pending = ExpectFrom(applianceId);
        if (!_listed)
        {
            return;
        }

        var now = _clock.GetUtcNow();
        if (!_rereads.TryGetValue(applianceId, out var recent))
        {
            _rereads[applianceId] = recent = [];
        }

        recent.RemoveAll(read => now - read >= RereadWindow);
        if (recent.Count >= RereadsPerHour)
        {
            pending.RetryAt = recent[0] + RereadWindow;
            LogUnstable(_logger, _appliances.GetValueOrDefault(applianceId)?.Info.Name ?? "An appliance", RereadsPerHour);
            return;
        }

        recent.Add(now);
        QueueRead(applianceId, pending);
    }

    private async Task RemoveAsync(string applianceId, CancellationToken live)
    {
        Forget(applianceId);
        _heardFrom.Remove(applianceId);
        _absentSince.Remove(applianceId);
        var saved = _saved!.SourcesOf(applianceId).ToList();
        _saved.Drop(applianceId);
        var sources = _appliances.TryRemove(applianceId, out var known) && known.IsRead
            ? ApplianceProjection.Project(known, _clock.GetUtcNow()).Select(device => device.SourceId).Union(saved, StringComparer.Ordinal)
            : saved;
        foreach (var source in sources)
        {
            _declared.Remove(source);
            _reportedOnline.Remove(source);
            await _host.DeviceEvents.DeviceRemovedAsync(source, live).ConfigureAwait(false);
        }
    }

    private async Task OnTickAsync(CancellationToken live)
    {
        var now = _clock.GetUtcNow();
        if (_listAgainAt <= now)
        {
            _listAgainAt = null;
            _reader!.Queue(new ListJob(ReadsEverything: false));
        }

        foreach (var (applianceId, pending) in _pending.ToList())
        {
            if (pending.RetryAt <= now)
            {
                QueueRead(applianceId, pending);
            }

            if (now - pending.Since >= OldValuesLast)
            {
                await ShowOnlyNewValuesAsync(applianceId, pending, live).ConfigureAwait(false);
            }
        }

        foreach (var snapshot in _appliances.Values)
        {
            if (snapshot is { Online: true, IsRead: true } && snapshot.CountingRate != 0 && snapshot.RemainingSeconds(now) is not null
                && now - _countedDown.GetValueOrDefault(snapshot.Info.Id) >= CountdownInterval)
            {
                await PublishAsync(snapshot, live).ConfigureAwait(false);
            }
        }
    }

    private async Task ShowOnlyNewValuesAsync(string applianceId, PendingRead pending, CancellationToken live)
    {
        if (_appliances.GetValueOrDefault(applianceId) is not { IsRead: true } known || (known.Online && pending.ValuesAreCurrent))
        {
            return;
        }

        var current = pending.ValuesAreCurrent ? known : pending.WithoutOldValues(known);
        pending.ValuesAreCurrent = true;
        await StoreAsync(current with { Online = true }, live).ConfigureAwait(false);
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
            await ReportOnlineAsync(snapshot.Info.Id, false, live).ConfigureAwait(false);
            return;
        }

        _countedDown[snapshot.Info.Id] = now;
        var devices = ApplianceProjection.Project(snapshot, now);
        _saved!.Publish(snapshot.Info.Id, devices.Select(device => device.SourceId));
        foreach (var device in devices)
        {
            var fingerprint = ApplianceProjection.Fingerprint(device.Declared);
            if (_declared.GetValueOrDefault(device.SourceId) != fingerprint)
            {
                await _host.DeviceEvents.DeviceDiscoveredAsync(device.Declared, live).ConfigureAwait(false);
                _declared[device.SourceId] = fingerprint;
            }

            var shown = snapshot.Online && device.IsKnown;
            if (shown)
            {
                await _host.DeviceEvents.DeviceStateChangedAsync(device.SourceId, device.State, null, live).ConfigureAwait(false);
            }

            await ReportOnlineAsync(device.SourceId, shown, live).ConfigureAwait(false);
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
        foreach (var appliance in _appliances.Values)
        {
            _appliances[appliance.Info.Id] = appliance with { Online = false };
        }

        var shown = _reportedOnline.Where(reported => reported.Value).Select(reported => reported.Key);
        foreach (var source in shown.Union(_saved!.Ids.SelectMany(_saved.SourcesOf), StringComparer.Ordinal).ToList())
        {
            await ReportOnlineAsync(source, false, held).ConfigureAwait(false);
        }
    }

    private void ForgetAppliances()
    {
        ForgetPublished();
        _appliances.Clear();
        _absentSince.Clear();
        _saved!.Forget();
        (_absent, _absentLists) = (0, 0);
    }

    private void ForgetPublished()
    {
        _declared.Clear();
        _reportedOnline.Clear();
    }

    private string ConnectedMessage()
    {
        if (!_listed)
        {
            return "Connected to Home Connect; the list of appliances is being read.";
        }

        var appliances = _appliances.Values;
        var message = $"Connected to Home Connect: {appliances.Count} appliance(s), {appliances.Count(appliance => !appliance.Online)} offline.";
        if (_absent > 0)
        {
            message += $" {_absent} missing from the list of the account.";
        }

        if (appliances.Count(appliance => appliance.Refused.Count > 0) is var refused and > 0)
        {
            message += $" Home Connect refuses part of the data of {refused}.";
        }

        if (_waiting > 0)
        {
            return $"{message} {_waiting} being read.";
        }

        var unread = appliances.Count(appliance => !appliance.IsRead);
        return unread == 0 ? message : $"{message} {unread} appear in Reeve when they first connect.";
    }

    private async Task ResyncAsync(Resync resync, CancellationToken live)
    {
        try
        {
            ForgetPublished();
            foreach (var snapshot in _appliances.Values)
            {
                await PublishAsync(snapshot, live).ConfigureAwait(false);
            }

            if (_listed && _clock.GetUtcNow() - _lastFullRead >= ResyncRereadAfter)
            {
                ReadEverythingAgain(valuesAreCurrent: true);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Appliance} connected to Home Connect more than {Count} times within an hour. To keep within the request limit it is not read again until the hour is over; changes it reports still arrive.")]
    private static partial void LogUnstable(ILogger logger, string appliance, int count);
}
