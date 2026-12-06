using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Plugins.DiscordWebhook;

public sealed partial class DiscordAlertSubscriber : ISystemAlertSubscriber
{
    internal const int QueueCapacity = 256;

    internal static readonly TimeSpan MaxRateLimitWait = TimeSpan.FromSeconds(30);
    private const int MaxAttempts = 4;

    private const int Yellow = 16776960;
    private const int Red = 16711680;

    private static readonly string PluginTypeName = typeof(DiscordWebhookPlugin).FullName!;

    private readonly IOutputPluginLocator pluginLocator;
    private readonly ISettingsStoreAccess? settings;
    private readonly IHttpEgress? egress;
    private readonly TimeProvider timeProvider;
    private readonly ILogger logger;

    private readonly Channel<RepairsIssueRaisedEvent> queue =
        Channel.CreateBounded<RepairsIssueRaisedEvent>(new BoundedChannelOptions(QueueCapacity) { SingleReader = true });
    private int pending;

    public DiscordAlertSubscriber(IPluginHostServices host, ILogger<DiscordAlertSubscriber> logger)
    {
        ArgumentNullException.ThrowIfNull(host);
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        pluginLocator = host.TryGet<IOutputPluginLocator>()
            ?? throw new InvalidOperationException(
                "DiscordAlertSubscriber requires IOutputPluginLocator to be reachable through the plugin host facade.");
        settings = host.TryGet<ISettingsStoreAccess>();
        egress = host.TryGet<IHttpEgress>();
        timeProvider = host.TryGet<TimeProvider>() ?? TimeProvider.System;
        if (ExecutionContext.IsFlowSuppressed())
            _ = Task.Run(DrainAsync);
        else
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(DrainAsync);
    }

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        if (string.Equals(alert.Severity, nameof(IssueSeverity.Info), StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        Interlocked.Increment(ref pending);
        if (!queue.Writer.TryWrite(alert))
        {
            Interlocked.Decrement(ref pending);
            logger.LogWarning("DiscordAlertSubscriber: {Capacity} alerts are already waiting; dropping {AlertCode}.",
                QueueCapacity, alert.Code);
        }

        return Task.CompletedTask;
    }

    internal async Task WhenIdleAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (Volatile.Read(ref pending) > 0)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"{pending} alert(s) still queued after {timeout}.");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private async Task DrainAsync()
    {
        await foreach (var alert in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await PostAsync(alert).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "DiscordAlertSubscriber: posting {AlertCode} failed.", alert.Code);
            }
            finally
            {
                Interlocked.Decrement(ref pending);
            }
        }
    }

    private async Task PostAsync(RepairsIssueRaisedEvent alert)
    {
        var targets = pluginLocator.GetOutputPlugins()
            .Where(e => e.Plugin.GetType().FullName == PluginTypeName)
            .Select(e => e.InstanceId)
            .ToList();
        if (targets.Count == 0)
            return;
        if (settings is null || egress is null)
        {
            logger.LogWarning(
                "DiscordAlertSubscriber: the 'settings' and 'http.outbound' permissions are both needed to post {AlertCode}.",
                alert.Code);
            return;
        }

        var color = string.Equals(alert.Severity, nameof(IssueSeverity.Warning), StringComparison.OrdinalIgnoreCase)
            ? Yellow
            : Red;
        var content = string.IsNullOrWhiteSpace(alert.FixHint) ? alert.Message : $"{alert.Message}\n\n{alert.FixHint}";

        foreach (var instanceId in targets)
        {
            IReadOnlyDictionary<string, string> config;
            try
            {
                config = await settings.WithSettingsStoreAsync(
                    (store, ct) => store.GetInstanceConfigAsync(instanceId, ct), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "DiscordAlertSubscriber: could not read instance {InstanceId}'s config; {AlertCode} not posted.",
                    instanceId, alert.Code);
                continue;
            }

            DiscordPostResult result;
            try
            {
                result = await PostHonouringRateLimitAsync(config, content, alert.Code, color).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = new DiscordPostResult(false, ex.GetType().Name);
            }

            if (result.Success)
                LogAlertPosted(logger, alert.Code, alert.Severity, instanceId);
            else
                LogAlertPostFailed(logger, alert.Code, instanceId, result.Error);
        }
    }

    private async Task<DiscordPostResult> PostHonouringRateLimitAsync(
        IReadOnlyDictionary<string, string> config, string content, string title, int color)
    {
        for (var attempt = 1; ; attempt++)
        {
            var client = egress!.CreateHttpClient(new PluginHttpClientOptions
            {
                Timeout = DiscordWebhookPoster.Timeout,
            });
            var result = await DiscordWebhookPoster
                .PostAsync(client, config, content, title, color, CancellationToken.None).ConfigureAwait(false);
            if (result.Success || result.RetryAfter is not { } wait || wait > MaxRateLimitWait || attempt == MaxAttempts)
                return result;

            LogRateLimited(logger, title, wait);
            await Task.Delay(wait, timeProvider).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "DiscordAlertSubscriber: posted {AlertCode} ({Severity}) to instance {InstanceId}.")]
    private static partial void LogAlertPosted(ILogger logger, string alertCode, string severity, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "DiscordAlertSubscriber: could not post {AlertCode} to instance {InstanceId}: {Error}")]
    private static partial void LogAlertPostFailed(ILogger logger, string alertCode, Guid instanceId, string? error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "DiscordAlertSubscriber: rate-limited on {AlertCode}; retrying in {Wait}.")]
    private static partial void LogRateLimited(ILogger logger, string alertCode, TimeSpan wait);
}
