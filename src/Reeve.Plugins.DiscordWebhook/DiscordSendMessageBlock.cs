using System.Diagnostics.CodeAnalysis;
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
        if (!TryReadInputs(inputs, out var message, out var inputError))
            return Result(false, inputError!);

        var instanceId = message.InstanceId;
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

        if (!TryReadWebhookUrl(config, instanceId, out var webhookUrl, out var webhookError))
            return Result(false, webhookError!);

        var displayName = config.TryGetValue("DisplayName", out var dn) && !string.IsNullOrEmpty(dn)
            ? dn : "Reeve";
        var avatarUrl = config.TryGetValue("AvatarUrl", out var av) && !string.IsNullOrEmpty(av)
            ? av : null;

        var payload = DiscordPayload.Create(
            displayName, avatarUrl, message.Content,
            message.EmbedTitle is not null ? new DiscordEmbed(message.EmbedTitle, message.Content, message.EmbedColor) : null,
            message.AllowMentions);

        var egress = context.HostServices?.TryGet<IHttpEgress>();
        if (egress is null)
            return Result(false, "The Discord webhook block requires the 'http.outbound' capability to post to Discord.");

        var httpClient = egress.CreateHttpClient(new PluginHttpClientOptions
        {
            Timeout = TimeSpan.FromSeconds(5),
        });
        return await PostAsync(httpClient, webhookUrl, payload, cancellationToken);
    }

    private readonly record struct MessageInputs(Guid InstanceId, string Content, string? EmbedTitle, int? EmbedColor, bool AllowMentions);

    private static bool TryReadInputs(IReadOnlyDictionary<string, object?> inputs, out MessageInputs message, out string? error)
    {
        message = default;

        foreach (var name in (string[])["InstanceId", "Content", "EmbedTitle"])
        {
            if (inputs.GetValueOrDefault(name) is not (null or string))
            {
                error = $"{name} must be text.";
                return false;
            }
        }

        if (inputs.GetValueOrDefault("InstanceId") is not string { Length: > 0 } instanceIdStr ||
            !Guid.TryParse(instanceIdStr, out var instanceId))
        {
            error = "InstanceId is required and must be a valid Guid.";
            return false;
        }

        if (!TryReadEmbedColor(inputs.GetValueOrDefault("EmbedColor"), out var embedColor))
        {
            error = "EmbedColor must be a whole number from 0 to 16777215.";
            return false;
        }

        if (!TryReadAllowMentions(inputs.GetValueOrDefault("AllowMentions"), out var allowMentions))
        {
            error = "AllowMentions must be true or false.";
            return false;
        }

        message = new MessageInputs(
            instanceId,
            inputs.GetValueOrDefault("Content") as string ?? string.Empty,
            inputs.GetValueOrDefault("EmbedTitle") as string,
            embedColor,
            allowMentions);
        error = null;
        return true;
    }

    private static bool TryReadEmbedColor(object? raw, out int? embedColor)
    {
        embedColor = null;
        switch (raw)
        {
            case null:
                return true;
            case double d when d == Math.Floor(d) && d is >= 0 and <= 0xFFFFFF:
                embedColor = (int)d;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadAllowMentions(object? raw, out bool allowMentions)
    {
        allowMentions = false;
        switch (raw)
        {
            case null:
                return true;
            case bool b:
                allowMentions = b;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadWebhookUrl(
        IReadOnlyDictionary<string, string> config, Guid instanceId, [NotNullWhen(true)] out Uri? webhookUrl, out string? error)
    {
        webhookUrl = null;

        if (!config.TryGetValue("WebhookUrl", out var configured) || string.IsNullOrWhiteSpace(configured))
        {
            error = $"Discord webhook plugin instance '{instanceId}' has no WebhookUrl configured.";
            return false;
        }

        if (!DiscordWebhookUrl.TryParse(configured, out webhookUrl))
        {
            error = DiscordWebhookUrl.Invalid;
            return false;
        }

        error = null;
        return true;
    }

    private static async Task<IReadOnlyDictionary<string, object?>> PostAsync(
        HttpClient httpClient, Uri webhookUrl, HttpContent payload, CancellationToken cancellationToken)
    {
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
