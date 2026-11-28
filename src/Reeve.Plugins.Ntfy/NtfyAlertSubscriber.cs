using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Plugins.Ntfy;

public sealed class NtfyAlertSubscriber : ISystemAlertSubscriber
{
    internal const int QueueCapacity = 256;

    private static readonly string PluginTypeName = typeof(NtfyPlugin).FullName!;

    private readonly IOutputPluginLocator pluginLocator;
    private readonly ISettingsStoreAccess? settings;
    private readonly ILogger logger;

    private readonly Channel<RepairsIssueRaisedEvent> queue =
        Channel.CreateBounded<RepairsIssueRaisedEvent>(new BoundedChannelOptions(QueueCapacity) { SingleReader = true });
    private int pending;

    public NtfyAlertSubscriber(IPluginHostServices host, ILogger<NtfyAlertSubscriber> logger)
    {
        ArgumentNullException.ThrowIfNull(host);
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        pluginLocator = host.TryGet<IOutputPluginLocator>()
            ?? throw new InvalidOperationException("NtfyAlertSubscriber requires IOutputPluginLocator from the plugin host facade.");
        settings = host.TryGet<ISettingsStoreAccess>();
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(DrainAsync);
    }

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        if (LevelFor(alert.Severity) is null)
            return Task.CompletedTask;

        Interlocked.Increment(ref pending);
        if (!queue.Writer.TryWrite(alert))
        {
            Interlocked.Decrement(ref pending);
            logger.LogWarning("NtfyAlertSubscriber: {Capacity} alerts are already waiting; dropping {AlertCode}.",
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
                await PublishAsync(alert).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "NtfyAlertSubscriber: publishing {AlertCode} failed.", alert.Code);
            }
            finally
            {
                Interlocked.Decrement(ref pending);
            }
        }
    }

    private async Task PublishAsync(RepairsIssueRaisedEvent alert)
    {
        var level = LevelFor(alert.Severity)!;
        var message = string.IsNullOrWhiteSpace(alert.FixHint) ? alert.Message : $"{alert.Message}\n\n{alert.FixHint}";

        var targets = pluginLocator.GetOutputPlugins()
            .Where(e => e.Plugin.GetType().FullName == PluginTypeName)
            .Select(e => (e.InstanceId, Sink: e.Plugin as INotificationSink))
            .Where(e => e.Sink is not null);
        foreach (var (instanceId, sink) in targets)
        {
            if (!await ForwardsAlertsAsync(instanceId).ConfigureAwait(false))
                continue;

            try
            {
                await sink!.SendNotificationAsync(alert.Code, message, level, userId: null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning("NtfyAlertSubscriber: {AlertCode} was not delivered by instance {InstanceId}: {Error}",
                    alert.Code, instanceId, ex.Message);
            }
        }
    }

    private async Task<bool> ForwardsAlertsAsync(Guid instanceId)
    {
        if (settings is null)
            return true;
        try
        {
            var config = await settings.WithSettingsStoreAsync(
                (store, ct) => store.GetInstanceConfigAsync(instanceId, ct), CancellationToken.None).ConfigureAwait(false);
            return NtfySettings.ForwardsSystemAlerts(config.GetValueOrDefault(NtfySettings.ForwardSystemAlertsKey));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "NtfyAlertSubscriber: could not read instance {InstanceId}'s config; forwarding.", instanceId);
            return true;
        }
    }

    internal static string? LevelFor(string severity)
    {
        if (!Enum.TryParse<IssueSeverity>(severity, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            return "warning";

        return parsed switch
        {
            IssueSeverity.Info => null,
            IssueSeverity.Warning => "warning",
            IssueSeverity.Error => "error",
            _ => "critical",
        };
    }
}
