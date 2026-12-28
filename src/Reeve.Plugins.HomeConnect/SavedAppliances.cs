using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeConnect.Devices;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect;

internal sealed record SavedEvent(JsonElement Value, string? Name, DateTimeOffset ReportedAt);

internal sealed record SavedAppliance(ImmutableSortedSet<string> Sources, ImmutableDictionary<string, SavedEvent> Events)
{
    public static SavedAppliance Empty { get; } = new(
        ImmutableSortedSet.Create<string>(StringComparer.Ordinal), ImmutableDictionary.Create<string, SavedEvent>(StringComparer.Ordinal));
}

internal sealed record ApplianceRecord(Guid Holder, ImmutableDictionary<string, SavedAppliance> Appliances);

internal sealed partial class SavedAppliances(Guid instanceId, ISettingsStoreAccess store, TimeProvider clock, ILogger logger)
{
    internal const string SettingKey = "home-connect-appliances";

    private static readonly TimeSpan StoreLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LateWritesEnd = TimeSpan.FromMinutes(1);
    private static readonly ImmutableDictionary<string, SavedAppliance> Nothing =
        ImmutableDictionary.Create<string, SavedAppliance>(StringComparer.Ordinal);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private Guid _holder;
    private DateTimeOffset _loadedAt;
    private ImmutableHashSet<(string Appliance, string Event)> _inDoubt = [];
    private bool _loaded;
    private volatile ImmutableDictionary<string, SavedAppliance> _appliances = Nothing;
    private volatile ImmutableDictionary<string, SavedAppliance> _written = Nothing;
    private volatile bool _earlierUnreadable;
    private volatile bool _saveFailed;

    public bool EarlierUnreadable => _earlierUnreadable;

    public bool SaveFailed => _saveFailed;

    public IEnumerable<string> Ids => _appliances.Keys;

    public IEnumerable<string> SourcesOf(string applianceId) => _appliances.GetValueOrDefault(applianceId)?.Sources ?? [];

    private bool MayBeOverwritten => _loaded && clock.GetUtcNow() - _loadedAt < LateWritesEnd;

    private bool HasChanges => !ReferenceEquals(_appliances, _written);

    public void Forget()
    {
        _loaded = false;
        (_appliances, _written) = (Nothing, Nothing);
        (_earlierUnreadable, _saveFailed) = (false, false);
    }

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (_loaded)
        {
            return;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(StoreLimit);
        try
        {
            _holder = Guid.NewGuid();
            await store.WithSettingsStoreAsync(async (settings, token) =>
            {
                _appliances = await ReadEarlierAsync(settings, token).ConfigureAwait(false);
                await WriteAsync(settings, _appliances, token).ConfigureAwait(false);
            }, limit.Token).ConfigureAwait(false);
            _written = _appliances;
            _loadedAt = clock.GetUtcNow();
            _loaded = true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HomeConnectException(HomeConnectFailure.Unreachable,
                "The saved alarms of the appliances could not be read from Reeve or written back, so no appliance is shown until that works.", inner: ex);
        }
    }

    public ApplianceSnapshot AddTo(ApplianceSnapshot snapshot)
        => _appliances.TryGetValue(snapshot.Info.Id, out var saved)
            ? snapshot.WithEvents(
                saved.Events.Select(entry => new ApplianceItem(entry.Key, entry.Value.Value, entry.Value.Name, null, null)
                {
                    InDoubtSince = _inDoubt.Contains((snapshot.Info.Id, entry.Key)) ? entry.Value.ReportedAt : null,
                }).ToList(),
                clock.GetUtcNow())
            : snapshot;

    public void DoubtEverything() => _inDoubt = [.. _appliances.SelectMany(saved => saved.Value.Events.Keys.Select(key => (saved.Key, key)))];

    public void Doubt(string applianceId)
        => _inDoubt = _inDoubt.Union((_appliances.GetValueOrDefault(applianceId) ?? SavedAppliance.Empty).Events.Keys.Select(key => (applianceId, key)));

    public void Hear(StreamEvent message, DateTimeOffset at)
    {
        var known = (_appliances.GetValueOrDefault(message.ApplianceId) ?? SavedAppliance.Empty).Events;
        var changed = known;
        foreach (var item in message.Items.Select(ApplianceItem.Read).OfType<ApplianceItem>().Where(item => ApplianceKeys.IsEvent(item.Key)))
        {
            _inDoubt = _inDoubt.Remove((message.ApplianceId, item.Key));
            var before = changed.GetValueOrDefault(item.Key);
            if (item.Value is { } value && before?.Value.GetRawText() != value.GetRawText())
            {
                changed = changed.SetItem(item.Key, new SavedEvent(value, item.Name ?? before?.Name, at));
            }
        }

        if (!ReferenceEquals(changed, known))
        {
            Change(message.ApplianceId, saved => saved with { Events = changed });
        }
    }

    public void Publish(string applianceId, IEnumerable<string> sources)
    {
        var known = _appliances.GetValueOrDefault(applianceId)?.Sources ?? SavedAppliance.Empty.Sources;
        var all = known.Union(sources);
        if (!ReferenceEquals(all, known))
        {
            Change(applianceId, saved => saved with { Sources = all });
        }
    }

    private void Change(string applianceId, Func<SavedAppliance, SavedAppliance> change)
    {
        _appliances = _appliances.SetItem(applianceId, change(_appliances.GetValueOrDefault(applianceId) ?? SavedAppliance.Empty));
        _changes.Writer.TryWrite(true);
    }

    public void Drop(string applianceId)
    {
        _appliances = _appliances.Remove(applianceId);
        SaveAgain();
    }

    public void SaveAgain()
    {
        if (HasChanges || MayBeOverwritten)
        {
            _changes.Writer.TryWrite(true);
        }
    }

    public async Task KeepSavedAsync(Func<CancellationToken, Task<bool>> isHeld, CancellationToken held, CancellationToken live)
    {
        await foreach (var _ in _changes.Reader.ReadAllAsync(live).ConfigureAwait(false))
        {
            await SaveAsync(isHeld, held).ConfigureAwait(false);
        }
    }

    public async Task SaveAsync(Func<CancellationToken, Task<bool>> isHeld, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(StoreLimit);
        try
        {
            await _turn.WaitAsync(limit.Token).ConfigureAwait(false);
            try
            {
                if (_loaded && (HasChanges || MayBeOverwritten))
                {
                    await SaveChangesAsync(isHeld, limit.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                _turn.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _saveFailed = true;
            LogNotSaved(logger, ex.GetType().Name);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SaveChangesAsync(Func<CancellationToken, Task<bool>> isHeld, CancellationToken cancellationToken)
    {
        var appliances = _appliances;
        await store.WithSettingsStoreAsync(async (settings, token) =>
        {
            if (ReferenceEquals(appliances, _written) && await IsStillOwnAsync(settings, token).ConfigureAwait(false))
            {
                return;
            }

            if (!await isHeld(token).ConfigureAwait(false))
            {
                LogTakenOver(logger);
                return;
            }

            await WriteAsync(settings, appliances, token).ConfigureAwait(false);
            _written = appliances;
        }, cancellationToken).ConfigureAwait(false);
        _saveFailed = false;
    }

    private async Task<bool> IsStillOwnAsync(IIntegrationSettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return (await settings.GetValueAsync(
                instanceId.ToString("N"), SettingKey, RecordJson.Default.ApplianceRecord, cancellationToken).ConfigureAwait(false))?.Holder == _holder;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<ImmutableDictionary<string, SavedAppliance>> ReadEarlierAsync(
        IIntegrationSettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            var stored = await settings.GetValueAsync(
                instanceId.ToString("N"), SettingKey, RecordJson.Default.ApplianceRecord, cancellationToken).ConfigureAwait(false);
            if (stored is null)
            {
                return Nothing;
            }

            return stored.Appliances is { } appliances && appliances.Values.All(saved => saved is { Sources: not null, Events: not null }
                && saved.Events.Values.All(entry => entry is { Value.ValueKind: not JsonValueKind.Undefined }))
                ? appliances
                : throw new JsonException();
        }
        catch (JsonException)
        {
            _earlierUnreadable = true;
            LogUnreadable(logger);
            return Nothing;
        }
    }

    private Task WriteAsync(
        IIntegrationSettingsStore settings, ImmutableDictionary<string, SavedAppliance> appliances,
        CancellationToken cancellationToken)
        => settings.SaveValueAsync(
            instanceId.ToString("N"), SettingKey, new ApplianceRecord(_holder, appliances), RecordJson.Default.ApplianceRecord,
            clock.GetUtcNow(), cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The saved alarms of the Home Connect appliances are damaged and were dropped. An alarm that began earlier is missing until the appliance reports it again.")]
    private static partial void LogUnreadable(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alarms of the Home Connect appliances could not be saved ({Reason}). The plugin tries again; if Reeve restarts before that, the last changes are lost.")]
    private static partial void LogNotSaved(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Another replica has taken over the Home Connect connection, so this one leaves the saved alarms alone.")]
    private static partial void LogTakenOver(ILogger logger);

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
    [JsonSerializable(typeof(ApplianceRecord))]
    private sealed partial class RecordJson : JsonSerializerContext;
}
