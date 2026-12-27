using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

internal sealed class RecordingSettings : ISettingsStoreAccess
{
    public bool FailSaves { get; set; }
    public bool FailReads { get; set; }
    private int saveAttempts;
    public int SaveAttempts => Volatile.Read(ref saveAttempts);
    public string? Value { get; set; }
    public Task? Gate { get; set; }
    private readonly TaskCompletionSource gateTaken = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool GateTaken => gateTaken.Task.IsCompleted;
    public Task WhenGateTaken => gateTaken.Task;
    public Action? OnSave { get; set; }
    public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct) => action(new Store(this), ct);
    public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct) => action(new Store(this), ct);

    internal static TValue? Stored<TValue>(string? value) => typeof(TValue) == typeof(JsonElement)
        ? (TValue)(object)(value is null ? default : JsonSerializer.SerializeToElement(value))
        : (TValue?)(object?)value;

    private sealed class Store(RecordingSettings owner) : IIntegrationSettingsStore
    {
        public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid id, CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        public Task SaveInstanceConfigAsync(Guid id, IReadOnlyDictionary<string, string> config, IEnumerable<string>? secrets, DateTimeOffset updatedAt, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteInstanceConfigAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAt, CancellationToken ct)
        {
            Interlocked.Increment(ref owner.saveAttempts);
            owner.OnSave?.Invoke();
            if (owner.FailSaves) throw new InvalidOperationException("save failed");
            owner.Value = value is JsonElement element ? element.GetString() : value?.ToString();
            return Task.CompletedTask;
        }
        public async Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken ct)
        {
            if (owner.Gate is { } gate)
            {
                owner.gateTaken.TrySetResult();
                await gate.WaitAsync(ct);
            }

            if (owner.FailReads) throw new InvalidOperationException("read failed");

            return Stored<TValue>(owner.Value);
        }
    }
}
