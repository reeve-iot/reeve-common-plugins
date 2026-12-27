using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Protocol;

internal sealed partial class RequestLogStore(
    Guid instanceId, ISettingsStoreAccess store, RequestBudget budget, TimeProvider clock, ILogger logger)
{
    internal const string SettingKey = "home-connect-requests";

    private const int SaveEvery = 10;

    private static readonly TimeSpan SaveLimit = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _turn = new(1, 1);

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var log = await store.WithSettingsStoreAsync(
                (settings, token) => settings.GetValueAsync(
                    instanceId.ToString("N"), SettingKey, RequestLogJson.Default.RequestLog, token), cancellationToken).ConfigureAwait(false);
            if (log is { Minutes: not null, Counts: not null })
            {
                budget.Import(log);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogNotRead(logger, ex.GetType().Name);
        }
    }

    public Task SaveOftenAsync() => budget.Unsaved >= SaveEvery ? SaveAsync() : Task.CompletedTask;

    public async Task SaveAsync()
    {
        if (budget.Unsaved == 0)
        {
            return;
        }

        await _turn.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            using var limit = new CancellationTokenSource(SaveLimit);
            var log = budget.Export();
            await store.WithSettingsStoreAsync(
                (settings, token) => settings.SaveValueAsync(
                    instanceId.ToString("N"), SettingKey, log, RequestLogJson.Default.RequestLog, clock.GetUtcNow(), token),
                limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            budget.SaveFailed();
            LogNotSaved(logger, ex.GetType().Name);
        }
        finally
        {
            _turn.Release();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The count of Home Connect requests could not be read ({Reason}), so it starts at zero.")]
    private static partial void LogNotRead(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The count of Home Connect requests could not be saved ({Reason}). After a restart the plugin may exceed the request limit.")]
    private static partial void LogNotSaved(ILogger logger, string reason);

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
    [JsonSerializable(typeof(RequestLog))]
    private sealed partial class RequestLogJson : JsonSerializerContext;
}
