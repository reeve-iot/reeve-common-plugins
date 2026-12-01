using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.DiscordWebhook;

public sealed class DiscordSendMessageBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        foreach (var name in (string[])["InstanceId", "Content", "EmbedTitle"])
            if (inputs.GetValueOrDefault(name) is not (null or string))
                return Result(false, $"{name} must be text.");

        if (inputs.GetValueOrDefault("InstanceId") is not string { Length: > 0 } instanceIdStr ||
            !Guid.TryParse(instanceIdStr, out var instanceId))
        {
            return Result(false, "InstanceId is required and must be a valid Guid.");
        }

        var content = inputs.GetValueOrDefault("Content") as string ?? string.Empty;
        var embedTitle = inputs.GetValueOrDefault("EmbedTitle") as string;
        int? embedColor = null;
        switch (inputs.GetValueOrDefault("EmbedColor"))
        {
            case null:
                break;
            case double d when d == Math.Floor(d) && d is >= 0 and <= 0xFFFFFF:
                embedColor = (int)d;
                break;
            default:
                return Result(false, "EmbedColor must be a whole number from 0 to 16777215.");
        }

        bool allowMentions;
        switch (inputs.GetValueOrDefault("AllowMentions"))
        {
            case null:
                allowMentions = false;
                break;
            case bool b:
                allowMentions = b;
                break;
            default:
                return Result(false, "AllowMentions must be true or false.");
        }

        var settings = context.HostServices?.TryGet<ISettingsStoreAccess>();
        if (settings is null)
            return Result(false, "The Discord webhook block requires the 'settings' capability to read the instance config.");

        IReadOnlyDictionary<string, string> config;
        try
        {
            config = await settings.WithSettingsStoreAsync(
                (store, c) => store.GetInstanceConfigAsync(instanceId, c),
                cancellationToken);
        }
        catch (Exception ex)
        {
            return Result(false, $"Failed to load Discord plugin config for instance '{instanceId}': {ex.Message}");
        }

        if (!config.TryGetValue("WebhookUrl", out var configured) || string.IsNullOrWhiteSpace(configured))
            return Result(false, $"Discord webhook plugin instance '{instanceId}' has no WebhookUrl configured.");
        if (!DiscordWebhookUrl.TryParse(configured, out var webhookUrl))
            return Result(false, DiscordWebhookUrl.Invalid);

        var displayName = config.TryGetValue("DisplayName", out var dn) && !string.IsNullOrEmpty(dn)
            ? dn : "Reeve";
        var avatarUrl = config.TryGetValue("AvatarUrl", out var av) && !string.IsNullOrEmpty(av)
            ? av : null;

        var payload = DiscordPayload.Create(
            displayName, avatarUrl, content, embedTitle is not null ? new DiscordEmbed(embedTitle, content, embedColor) : null,
            allowMentions);

        var egress = context.HostServices?.TryGet<IHttpEgress>();
        if (egress is null)
            return Result(false, "The Discord webhook block requires the 'http.outbound' capability to post to Discord.");

        var httpClient = egress.CreateHttpClient(new PluginHttpClientOptions
        {
            Timeout = TimeSpan.FromSeconds(5),
        });
        try
        {
            using var response = await httpClient.PostAsync(webhookUrl, payload, cancellationToken);
            if (response.IsSuccessStatusCode)
                return Result(true, string.Empty);

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return Result(false, $"Discord returned HTTP {(int)response.StatusCode}: {body}");
        }
        catch (OperationCanceledException)
        {
            return Result(false, "The request was cancelled.");
        }
        catch (HttpRequestException ex)
        {
            return Result(false, $"HTTP error sending to Discord: {ex.Message}");
        }
        catch (PluginEgressNotAllowedException ex)
        {
            return Result(false, ex.Message);
        }
    }

    private static IReadOnlyDictionary<string, object?> Result(bool success, string error) =>
        new Dictionary<string, object?>
        {
            ["Success"] = success,
            ["Error"] = error,
        };
}

public sealed class DiscordSendMessageBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "Discord.SendMessage";
    public string DisplayName => "Send Discord Message";
    public string Description => "Posts a message or embed to a Discord channel via a configured Discord webhook plugin instance.";
    public string Category => "Communication";

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition("InstanceId", "Discord Instance ID", PortValueType.String, true),
        new BlockPortDefinition("Content", "Message Content", PortValueType.String, true),
        new BlockPortDefinition("EmbedTitle", "Embed Title (optional)", PortValueType.String, false),
        new BlockPortDefinition("EmbedColor", "Embed Color (optional integer)", PortValueType.Number, false),
        new BlockPortDefinition("AllowMentions", "Allow mentions (optional, default false)", PortValueType.Boolean, false),
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition("Success", "Success", PortValueType.Boolean, false),
        new BlockPortDefinition("Error", "Error message (empty on success)", PortValueType.String, false),
    ];

    public IWorkflowBlockPlugin Create() => new DiscordSendMessageBlock();
}
