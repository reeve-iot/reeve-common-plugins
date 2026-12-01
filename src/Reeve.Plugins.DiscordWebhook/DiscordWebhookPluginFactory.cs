using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.DiscordWebhook;

public sealed partial class DiscordWebhookPluginFactory : IPluginFactory, IConfigFlowFactory
{
    public const string TypeId = "discord-webhook";

    [GeneratedRegex(
        @"^https://(discord\.com|ptb\.discord\.com|canary\.discord\.com)/api/webhooks/\d+/[A-Za-z0-9_\-]+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DiscordWebhookUrlRegex();

    internal static bool IsDiscordWebhookUrl(string url) => DiscordWebhookUrlRegex().IsMatch(url);

    internal const string NotADiscordWebhookUrl =
        "WebhookUrl is not an https://discord.com/api/webhooks/... URL, so nothing was posted. Enter the webhook URL again.";

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    public string PluginTypeId => TypeId;
    public string DisplayName => "Discord Webhook";
    public string Description => "Sends messages and system-alert embeds to a Discord channel via a webhook URL.";
    public PluginCategory Category => PluginCategory.Output;

    public IReadOnlyList<string> RequestedPermissions { get; } =
        [PluginPermissions.HttpOutbound, PluginPermissions.Settings];

    public IReadOnlyList<string> RequestedHosts { get; } =
        ["discord.com", "ptb.discord.com", "canary.discord.com"];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new("WebhookUrl", "Webhook URL", PluginConfigFieldType.Text, true, true, null,
            "The Discord webhook URL. Must start with https://discord.com/api/webhooks/."),
        new("DisplayName", "Display Name", PluginConfigFieldType.Text, false, false, "Reeve",
            "Optional username override shown in Discord."),
        new("AvatarUrl", "Avatar URL", PluginConfigFieldType.Text, false, false, null,
            "Optional avatar image URL for the webhook bot."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new DiscordWebhookPlugin(instanceId, config, host);

    public ConfigFlowStep? StartStep => ConfigFlowStep.InfoMessage(
        id: "step-info",
        title: "Connect a Discord Channel",
        description:
            "To connect a Discord channel, you need a Webhook URL.\n\n" +
            "1. Open your Discord server settings.\n" +
            "2. Go to Integrations → Webhooks → New Webhook.\n" +
            "3. Choose a channel, give it a name, and copy the Webhook URL.\n\n" +
            "Once you have the URL, click Continue to paste it in.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowContext context,
        CancellationToken ct)
    {
        return stepId switch
        {
            "step-info" => HandleInfoStep(),
            "step-form" => await HandleFormStepAsync(answers, context, ct),
            _ => new ConfigFlowResult.Error($"Unknown Discord webhook config-flow step '{stepId}'."),
        };
    }

    private static ConfigFlowResult HandleInfoStep()
    {
        return new ConfigFlowResult.NextStep(ConfigFlowStep.Form(
            id: "step-form",
            title: "Webhook Configuration",
            fields:
            [
                new("WebhookUrl", "Discord Webhook URL", PluginConfigFieldType.Text, true, true, null,
                    "Paste your Discord webhook URL here. It starts with https://discord.com/api/webhooks/."),
                new("DisplayName", "Display Name (optional)", PluginConfigFieldType.Text, false, false, "Reeve",
                    "The username that will appear in Discord for messages from this webhook."),
                new("AvatarUrl", "Avatar URL (optional)", PluginConfigFieldType.Text, false, false, null,
                    "URL of an image to use as the webhook bot's avatar."),
            ],
            description:
                "Enter your Discord webhook URL and optional appearance settings. " +
                "Reeve checks the URL with Discord when you continue; nothing is posted to the channel.",
            allowBack: true));
    }

    private static async Task<ConfigFlowResult> HandleFormStepAsync(
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowContext context,
        CancellationToken ct)
    {
        var webhookUrl = answers.TryGetValue("WebhookUrl", out var u) ? u?.ToString()?.Trim() : null;
        if (string.IsNullOrEmpty(webhookUrl))
            return new ConfigFlowResult.Retry("Webhook URL is required.");

        if (!DiscordWebhookUrlRegex().IsMatch(webhookUrl))
            return new ConfigFlowResult.Retry(
                "The URL doesn't look like a Discord webhook URL. " +
                "It should start with https://discord.com/api/webhooks/ followed by the webhook id and token.");

        var avatarUrl = answers.TryGetValue("AvatarUrl", out var av) ? av?.ToString()?.Trim() : null;
        if (!string.IsNullOrEmpty(avatarUrl) &&
            !Uri.TryCreate(avatarUrl, UriKind.Absolute, out _))
            return new ConfigFlowResult.Retry("Avatar URL must be a valid absolute URL, or leave it blank.");

        var displayName = answers.TryGetValue("DisplayName", out var dn) ? dn?.ToString()?.Trim() : null;

        var egress = context.HostServices.TryGet<IHttpEgress>();
        if (egress is null)
            return new ConfigFlowResult.Error("Discord Webhook plugin requires the 'http.outbound' capability.");
        var httpClient = egress.CreateHttpClient(new PluginHttpClientOptions
        {
            Timeout = ProbeTimeout,
        });
        try
        {
            using var response = await httpClient.GetAsync(webhookUrl, ct);

            if (response.IsSuccessStatusCode)
            {
                return new ConfigFlowResult.Finish(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["WebhookUrl"] = webhookUrl,
                    ["DisplayName"] = string.IsNullOrEmpty(displayName) ? "Reeve" : displayName,
                    ["AvatarUrl"] = avatarUrl ?? string.Empty,
                });
            }

            var errorMessage = await TryExtractDiscordErrorAsync(response);
            return new ConfigFlowResult.Retry(
                $"Discord rejected the webhook (HTTP {(int)response.StatusCode}). " +
                (string.IsNullOrEmpty(errorMessage)
                    ? "Please check the URL and try again."
                    : $"Discord says: {errorMessage}"));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ConfigFlowResult.Retry(
                $"Discord did not answer within {ProbeTimeout.TotalSeconds:0} seconds. Please try again.");
        }
        catch (HttpRequestException ex)
        {
            return new ConfigFlowResult.Retry(
                $"Could not reach Discord ({ex.Message}). Check your network and the webhook URL.");
        }
    }

    private static async Task<string?> TryExtractDiscordErrorAsync(HttpResponseMessage response)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(body)) return null;
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var msg))
                return msg.GetString();
        }
        catch
        {
        }
        return null;
    }
}
