using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeConnect.Devices;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect;

internal sealed record SavedEvent(JsonElement Value, string? Name);

internal sealed record EventRecord(Guid Holder, Dictionary<string, Dictionary<string, SavedEvent>> Appliances);

internal sealed partial class SavedEvents(Guid instanceId, ISettingsStoreAccess store, TimeProvider clock, ILogger logger)
{
    internal const string SettingKey = "home-connect-events";

    private static readonly TimeSpan StoreLimit = TimeSpan.FromSeconds(10);
    private static readonly ImmutableDictionary<string, ImmutableDictionary<string, SavedEvent>> Nothing =
        ImmutableDictionary.Create<string, ImmutableDictionary<string, SavedEvent>>(StringComparer.Ordinal);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private Guid _holder;
    private bool _loaded;
    private volatile ImmutableDictionary<string, ImmutableDictionary<string, SavedEvent>> _events = Nothing;
    private volatile ImmutableDictionary<string, ImmutableDictionary<string, SavedEvent>> _written = Nothing;
    private volatile bool _earlierUnreadable;
    private volatile bool _saveFailed;

    public bool EarlierUnreadable => _earlierUnreadable;

    public bool SaveFailed => _saveFailed;

    public IEnumerable<string> Appliances => _events.Keys;

    private bool HasChanges => !ReferenceEquals(_events, _written);

    public void Forget()
    {
        _loaded = false;
        (_events, _written) = (Nothing, Nothing);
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
                _events = await ReadEarlierAsync(settings, token).ConfigureAwait(false);
                await WriteAsync(settings, _events, token).ConfigureAwait(false);
            }, limit.Token).ConfigureAwait(false);
            _written = _events;
            _loaded = true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HomeConnectException(HomeConnectFailure.Unreachable,
                "The saved alarms of the appliances could not be read from Reeve or written back, so no appliance is shown until that works.", inner: ex);
        }
    }

    public ApplianceSnapshot AddTo(ApplianceSnapshot snapshot)
        => _events.TryGetValue(snapshot.Info.Id, out var events)
            ? snapshot.WithEvents(
                events.Select(saved => new ApplianceItem(saved.Key, saved.Value.Value, saved.Value.Name, null, null)).ToList(),
                clock.GetUtcNow())
            : snapshot;

    public void Hear(StreamEvent message)
    {
        var known = _events.GetValueOrDefault(message.ApplianceId) ?? ImmutableDictionary.Create<string, SavedEvent>(StringComparer.Ordinal);
        var changed = known;
        foreach (var item in message.Items.Select(ApplianceItem.Read).OfType<ApplianceItem>())
        {
            if (item.Value is { } value && ApplianceKeys.IsEvent(item.Key)
                && changed.GetValueOrDefault(item.Key)?.Value.GetRawText() != value.GetRawText())
            {
                changed = changed.SetItem(item.Key, new SavedEvent(value, item.Name ?? changed.GetValueOrDefault(item.Key)?.Name));
            }
        }

        if (!ReferenceEquals(changed, known))
        {
            _events = _events.SetItem(message.ApplianceId, changed);
            _changes.Writer.TryWrite(true);
        }
    }

    public void Drop(string applianceId)
    {
        _events = _events.Remove(applianceId);
        SaveAgain();
    }

    public void SaveAgain()
    {
        if (HasChanges)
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
                if (_loaded && HasChanges)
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
        var events = _events;
        await store.WithSettingsStoreAsync(async (settings, token) =>
        {
            var stored = await settings.GetValueAsync(
                instanceId.ToString("N"), SettingKey, EventsJson.Default.EventRecord, token).ConfigureAwait(false);
            if ((stored is not null && stored.Holder != _holder) || !await isHeld(token).ConfigureAwait(false))
            {
                LogTakenOver(logger);
                return;
            }

            await WriteAsync(settings, events, token).ConfigureAwait(false);
            _written = events;
        }, cancellationToken).ConfigureAwait(false);
        _saveFailed = false;
    }

    private async Task<ImmutableDictionary<string, ImmutableDictionary<string, SavedEvent>>> ReadEarlierAsync(
        IIntegrationSettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            var stored = await settings.GetValueAsync(
                instanceId.ToString("N"), SettingKey, EventsJson.Default.EventRecord, cancellationToken).ConfigureAwait(false);
            return stored is null
                ? Nothing
                : (stored.Appliances ?? throw new JsonException()).ToImmutableDictionary(
                    appliance => appliance.Key,
                    appliance => (appliance.Value ?? throw new JsonException())
                        .Where(saved => saved.Value is { Value.ValueKind: not JsonValueKind.Undefined })
                        .ToImmutableDictionary(StringComparer.Ordinal),
                    StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            _earlierUnreadable = true;
            LogUnreadable(logger);
            return Nothing;
        }
    }

    private Task WriteAsync(
        IIntegrationSettingsStore settings, ImmutableDictionary<string, ImmutableDictionary<string, SavedEvent>> events,
        CancellationToken cancellationToken)
        => settings.SaveValueAsync(
            instanceId.ToString("N"), SettingKey,
            new EventRecord(_holder, events.ToDictionary(
                appliance => appliance.Key, appliance => appliance.Value.ToDictionary(StringComparer.Ordinal), StringComparer.Ordinal)),
            EventsJson.Default.EventRecord, clock.GetUtcNow(), cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The saved alarms of the Home Connect appliances are damaged and were dropped. An alarm that began earlier is missing until the appliance reports it again.")]
    private static partial void LogUnreadable(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alarms of the Home Connect appliances could not be saved ({Reason}). The plugin tries again; if Reeve restarts before that, the last changes are lost.")]
    private static partial void LogNotSaved(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Another replica has taken over the Home Connect connection, so this one leaves the saved alarms alone.")]
    private static partial void LogTakenOver(ILogger logger);

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
    [JsonSerializable(typeof(EventRecord))]
    private sealed partial class EventsJson : JsonSerializerContext;
}
