using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Ntfy;

public sealed class NtfyPlugin : INotificationSink
{
    internal const string ChannelName = "ntfy";

    internal const string MissingEgress =
        "The ntfy plugin needs the 'http.outbound' permission; grant it on the plugin's permissions page.";

    private readonly IHttpEgress? egress;
    private readonly NtfySettings? settings;
    private readonly string? configError;

    private volatile string? lastDeliveryError;

    public NtfyPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        : this(instanceId, config, host.TryGet<IHttpEgress>(), host.Logger)
    {
    }

    internal NtfyPlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IHttpEgress? egress, ILogger logger)
    {
        this.egress = egress;
        if (!NtfySettings.TryParse(config, out settings, out configError))
            settings = null;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth()
    {
        var now = DateTimeOffset.UtcNow;
        if (settings is null)
            return new PluginHealthReport(PluginHealthStatus.NotConfigured, configError, now);
        if (egress is null)
            return new PluginHealthReport(PluginHealthStatus.Degraded, MissingEgress, now);
        if (lastDeliveryError is { } error)
            return new PluginHealthReport(PluginHealthStatus.Degraded, $"The last notification was not delivered: {error}", now);
        return new PluginHealthReport(PluginHealthStatus.Healthy, $"Publishing to {settings.ServerUri.Host}.", now);
    }

    public async Task SendNotificationAsync(
        string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        var result = await PublishAsync(title, message, level, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
            throw new InvalidOperationException($"The notification was not delivered to the ntfy channel: {result.Error}");
    }

    public async Task<IReadOnlyCollection<NotificationChannelResult>> TestNotificationAsync(
        string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default)
    {
        var result = await PublishAsync(title, message, level, cancellationToken).ConfigureAwait(false);
        return [new NotificationChannelResult(ChannelName, result.Success, result.Error)];
    }

    private async Task<NtfyPublishResult> PublishAsync(string title, string message, string? level, CancellationToken ct)
    {
        if (settings is null)
            return NtfyPublishResult.Failed($"The ntfy instance is not configured correctly: {configError}");
        if (egress is null)
            return NtfyPublishResult.Failed(MissingEgress);

        var (priority, tag) = NtfyPriority.ForLevel(level);
        var ntfyMessage = new NtfyMessage(
            settings.Topic, message, string.IsNullOrWhiteSpace(title) ? null : title, priority, tag is null ? null : [tag]);

        using var client = NtfyPublisher.CreateClient(egress);
        var result = await NtfyPublisher.PublishAsync(client, settings, ntfyMessage, ct).ConfigureAwait(false);
        lastDeliveryError = result.Success ? null : result.Error;
        return result;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
