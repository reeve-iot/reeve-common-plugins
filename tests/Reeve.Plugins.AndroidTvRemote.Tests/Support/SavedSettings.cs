using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.AndroidTvRemote.Tests.Support;

internal sealed class SavedSettings(Dictionary<string, string> config) : ISettingsStoreAccess, IIntegrationSettingsStore
{
    private readonly Lock gate = new();
    private Dictionary<string, string> current = config;

    public IReadOnlyDictionary<string, string> Current
    {
        get { lock (gate) return current; }
    }

    public IReadOnlyList<string> SecretFields { get; private set; } = [];

    public Exception? ReadFailure { get; set; }

    public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct) => action(this, ct);

    public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct) => action(this, ct);

    public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken) =>
        ReadFailure is { } failure ? Task.FromException<IReadOnlyDictionary<string, string>>(failure) : Task.FromResult(Current);

    public Task SaveInstanceConfigAsync(
        Guid instanceId, IReadOnlyDictionary<string, string> config, IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        lock (gate) current = new Dictionary<string, string>(config);
        SecretFields = [.. sensitiveFieldNames ?? []];
        return Task.CompletedTask;
    }

    public Task DeleteInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task SaveValueAsync<TValue>(string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task SaveValueAsync<TValue>(
        string integrationKey, string settingKey, TValue value, JsonTypeInfo<TValue> typeInfo, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, JsonTypeInfo<TValue> typeInfo, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}
