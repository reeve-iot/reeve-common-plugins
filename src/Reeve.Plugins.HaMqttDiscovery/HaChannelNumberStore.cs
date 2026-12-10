using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed partial class HaChannelNumberStore(Guid instanceId, ISettingsStoreAccess? settingsStore, ILogger logger)
{
    private const string ChannelMapSettingKey = "ha-mqtt-discovery-channel-numbers";

    private readonly SemaphoreSlim _persistLock = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _awaitingSave = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _unsavedFlushes = new(StringComparer.OrdinalIgnoreCase);

    public HaChannelNumberMap Numbers { get; } = new();

    public bool IsPersistent => settingsStore is not null;

    public int AwaitingSaveCount => _awaitingSave.Count;

    public void AwaitSave(string deviceId) => _awaitingSave.TryAdd(deviceId, 0);

    public void NoteUnsavedFlush(string deviceId) => _unsavedFlushes.TryAdd(deviceId, 0);

    public void StopAwaitingSave(string deviceId)
    {
        _awaitingSave.TryRemove(deviceId, out _);
        _unsavedFlushes.TryRemove(deviceId, out _);
    }

    public void ForgetAwaitingSaves()
    {
        _awaitingSave.Clear();
        _unsavedFlushes.Clear();
    }

    public async Task SaveForFlushedDeviceAsync(string deviceId, CancellationToken ct)
    {
        if (!_awaitingSave.ContainsKey(deviceId) && !_unsavedFlushes.ContainsKey(deviceId))
            return;
        try
        {
            await PersistAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AwaitSave(deviceId);
            throw;
        }
        StopAwaitingSave(deviceId);
    }

    public async Task PersistAsync(CancellationToken ct)
    {
        if (settingsStore is null) return;
        await _persistLock.WaitAsync(ct);
        try
        {
            var storedJson = await settingsStore.WithSettingsStoreAsync(
                (store, token) => store.GetValueAsync(instanceId.ToString("N"), ChannelMapSettingKey, HaJson.Default.String, token), ct);
            var storedMap = HaChannelNumberMap.Deserialize(storedJson);
            Numbers.MergeFrom(storedMap);
            var json = Numbers.Serialize();
            if (string.Equals(json, storedJson, StringComparison.Ordinal)) return;
            await settingsStore.WithSettingsStoreAsync(
                (store, token) => store.SaveValueAsync(instanceId.ToString("N"), ChannelMapSettingKey, json, HaJson.Default.String, DateTimeOffset.UtcNow, token), ct);
        }
        finally
        {
            _persistLock.Release();
        }
    }

    public async Task MergeStoredAsync(CancellationToken ct)
    {
        if (settingsStore is null) return;
        string? json;
        try
        {
            json = await settingsStore.WithSettingsStoreAsync(
                (store, token) => store.GetValueAsync(instanceId.ToString("N"), ChannelMapSettingKey, HaJson.Default.String, token), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new HaMqttDiscoveryPlugin.ChannelMapUnreadableException(ex);
        }
        if (string.IsNullOrWhiteSpace(json))
            LogNoSavedChannelMap(logger, instanceId);
        var stored = HaChannelNumberMap.Deserialize(json, out var corrupt);
        if (corrupt)
            LogCorruptChannelMap(logger, instanceId);
        Numbers.MergeFrom(stored);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[HaDiscovery:{Id}] No saved channel-number map; initializing channel numbers from discovery.")]
    private static partial void LogNoSavedChannelMap(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[HaDiscovery:{Id}] Saved channel-number map is corrupt; initializing a new map.")]
    private static partial void LogCorruptChannelMap(ILogger logger, Guid id);
}
