using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.Ntfy;

public sealed class NtfyPublishBlock : IWorkflowBlockPlugin
{
    internal const string MessageKey = "Message";

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        if (!TryReadRequest(inputs, out var request, out var inputError))
            return Result(NtfyPublishResult.Failed(inputError!));

        var instanceId = request.InstanceId;

        var settingsAccess = context.HostServices?.TryGet<ISettingsStoreAccess>();
        if (settingsAccess is null)
            return Result(NtfyPublishResult.Failed("The ntfy block needs the 'settings' permission to read its instance's configuration."));

        var egress = context.HostServices?.TryGet<IHttpEgress>();
        if (egress is null)
            return Result(NtfyPublishResult.Failed(NtfyPlugin.MissingEgress));

        IReadOnlyDictionary<string, string> config;
        try
        {
            config = await settingsAccess.WithSettingsStoreAsync(
                (store, ct) => store.GetInstanceConfigAsync(instanceId, ct), cancellationToken).ConfigureAwait(false);
        }
        catch (PluginPermissionDeniedException)
        {
            return Result(NtfyPublishResult.Failed($"'{instanceId}' is not the id of an ntfy plugin instance."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Result(NtfyPublishResult.Failed($"Could not load the configuration of ntfy instance '{instanceId}' ({ex.GetType().Name})."));
        }

        if (!NtfySettings.TryParse(config, out var settings, out var error))
            return Result(NtfyPublishResult.Failed($"ntfy instance '{instanceId}' is not configured correctly: {error}"));

        var ntfyMessage = new NtfyMessage(
            request.TopicOverride ?? settings!.Topic,
            request.Message,
            Text(inputs, "Title"),
            request.Priority,
            request.Tags,
            request.Click);

        using var client = NtfyPublisher.CreateClient(egress);
        return Result(await NtfyPublisher.PublishAsync(client, settings!, ntfyMessage, cancellationToken).ConfigureAwait(false));
    }

    private sealed record PublishRequest(
        Guid InstanceId, string Message, int? Priority, IReadOnlyList<string>? Tags, string? TopicOverride, string? Click);

    private static bool TryReadRequest(IReadOnlyDictionary<string, object?> inputs, out PublishRequest request, out string? error)
    {
        request = null!;

        if (TextInputs.FirstOrDefault(name => inputs.GetValueOrDefault(name) is not (null or string)) is { } notText)
        {
            error = $"{notText} must be text.";
            return false;
        }

        if (Text(inputs, "InstanceId") is not { } instanceText || !Guid.TryParse(instanceText, out var instanceId))
        {
            error = "InstanceId is required and must be the id of an ntfy plugin instance.";
            return false;
        }

        if (Text(inputs, MessageKey) is not { } message)
        {
            error = "Message is required.";
            return false;
        }

        inputs.TryGetValue("Priority", out var priorityInput);
        if (!NtfyPriority.TryParse(priorityInput, out var priority))
        {
            error = "Priority must be 1–5 or one of min, low, default, high, urgent.";
            return false;
        }

        if (!TryTags(inputs.GetValueOrDefault("Tags"), out var tags))
        {
            error = "Tags must be text: comma-separated tags.";
            return false;
        }

        var topicOverride = Text(inputs, "Topic");
        if (topicOverride is not null && !NtfySettings.IsValidTopic(topicOverride))
        {
            error = "Topic may contain only letters, digits, '-' and '_' (at most 64 characters).";
            return false;
        }

        var click = Text(inputs, "ClickUrl");
        if (click is not null && !IsHttpUrl(click))
        {
            error = "ClickUrl must be an absolute http:// or https:// URL.";
            return false;
        }

        request = new PublishRequest(instanceId, message, priority, tags, topicOverride, click);
        error = null;
        return true;
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static readonly string[] TextInputs = ["InstanceId", MessageKey, "Title", "Topic", "ClickUrl"];

    private static string? Text(IReadOnlyDictionary<string, object?> inputs, string name) =>
        inputs.GetValueOrDefault(name) is string text && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    private static bool TryTags(object? tags, out IReadOnlyList<string>? parsed)
    {
        parsed = null;
        if (tags is null)
            return true;
        if (tags is not string text)
            return false;
        var parts = text.Split(',').Select(t => t.Trim()).Where(t => t.Length > 0).ToArray();
        parsed = parts.Length > 0 ? parts : null;
        return true;
    }

    private static IReadOnlyDictionary<string, object?> Result(NtfyPublishResult result) =>
        new Dictionary<string, object?>
        {
            ["Success"] = result.Success,
            ["Error"] = result.Error ?? string.Empty,
            ["MessageId"] = result.MessageId ?? string.Empty,
        };
}

public sealed class NtfyPublishBlockFactory : IWorkflowBlockFactory
{
    public const string TypeId = "Ntfy.Publish";

    public string BlockTypeId => TypeId;
    public string DisplayName => "Publish to ntfy";
    public string Description => "Publishes a message to an ntfy topic through a configured ntfy plugin instance.";
    public string Category => "Communication";

    public bool IsIdempotent => false;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("InstanceId", "ntfy Instance ID", PortValueType.String, true),
        new(NtfyPublishBlock.MessageKey, NtfyPublishBlock.MessageKey, PortValueType.String, true),
        new("Title", "Title (optional)", PortValueType.String, false),
        new("Priority", "Priority (optional: 1–5 or min/low/default/high/urgent)", PortValueType.String, false),
        new("Tags", "Tags (optional, comma-separated; emoji short codes render as icons)", PortValueType.String, false),
        new("ClickUrl", "Click URL (optional)", PortValueType.String, false),
        new("Topic", "Topic (optional, overrides the instance's topic)", PortValueType.String, false),
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Success", "Success", PortValueType.Boolean, false),
        new("Error", "Error message (empty on success)", PortValueType.String, false),
        new("MessageId", "ntfy message id (empty on failure)", PortValueType.String, false),
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new("InstanceId", "ntfy instance", ConfigFieldType.String, false,
            Description: "The id of the ntfy plugin instance to publish through."),
        new(NtfyPublishBlock.MessageKey, NtfyPublishBlock.MessageKey, ConfigFieldType.String, false, Description: "The message body."),
        new("Title", "Title", ConfigFieldType.String, false, Description: "Shown above the message."),
        new("Priority", "Priority", ConfigFieldType.String, false, DefaultValue: "default",
            Description: "1–5, or min, low, default, high, urgent."),
        new("Tags", "Tags", ConfigFieldType.String, false,
            Description: "Comma-separated. Emoji short codes such as warning or door render as icons."),
        new("ClickUrl", "Click URL", ConfigFieldType.String, false, Description: "Opened when the notification is tapped."),
        new("Topic", "Topic", ConfigFieldType.String, false, Description: "Overrides the instance's topic for this message."),
    ];

    public IWorkflowBlockPlugin Create() => new NtfyPublishBlock();
}
