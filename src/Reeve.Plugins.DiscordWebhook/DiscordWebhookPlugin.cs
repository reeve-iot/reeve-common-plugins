using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.DiscordWebhook;

public sealed class DiscordWebhookPlugin : IOutputPlugin
{
    internal const string HttpClientName = "DiscordWebhook";

    private readonly Guid instanceId;
    private readonly IReadOnlyDictionary<string, string> config;
    private readonly IPluginHostServices? host;
    private readonly IHttpClientFactory? httpClientFactory;
    private readonly ILogger logger;

    public DiscordWebhookPlugin(
        Guid instanceId,
        IReadOnlyDictionary<string, string> config,
        IPluginHostServices host)
    {
        this.instanceId = instanceId;
        this.config = config;
        this.host = host;
        this.logger = host.Logger;
    }

    internal DiscordWebhookPlugin(
        Guid instanceId,
        IReadOnlyDictionary<string, string> config,
        IHttpClientFactory httpClientFactory,
        ILogger logger)
    {
        this.instanceId = instanceId;
        this.config = config;
        this.httpClientFactory = httpClientFactory;
        this.logger = logger;
    }

    private HttpClient CreateHttpClient()
    {
        if (host is not null)
        {
            var egress = host.TryGet<IHttpEgress>()
                ?? throw new InvalidOperationException("Discord Webhook plugin requires the 'http.outbound' capability.");
            return egress.CreateHttpClient(new PluginHttpClientOptions
            {
                Timeout = DiscordWebhookPoster.Timeout,
            });
        }

        var client = httpClientFactory!.CreateClient(HttpClientName);
        client.Timeout = DiscordWebhookPoster.Timeout;
        return client;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth()
    {
        if (!config.TryGetValue("WebhookUrl", out var url) || string.IsNullOrWhiteSpace(url))
            return new PluginHealthReport(PluginHealthStatus.Degraded, "Webhook URL is not configured.", DateTimeOffset.UtcNow);

        return DiscordWebhookUrl.TryParse(url, out _)
            ? new PluginHealthReport(PluginHealthStatus.Healthy, "Discord webhook plugin is configured.", DateTimeOffset.UtcNow)
            : new PluginHealthReport(PluginHealthStatus.Degraded, DiscordWebhookUrl.Invalid, DateTimeOffset.UtcNow);
    }

    public async Task<(bool Success, string? Error)> SendMessageAsync(
        string content,
        string? embedTitle = null,
        int? embedColor = null,
        CancellationToken cancellationToken = default)
    {
        var result = await DiscordWebhookPoster
            .PostAsync(CreateHttpClient(), config, content, embedTitle, embedColor, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
            logger.LogWarning("Discord webhook plugin {InstanceId}: send failed — {Error}", instanceId, result.Error);
        return (result.Success, result.Error);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
