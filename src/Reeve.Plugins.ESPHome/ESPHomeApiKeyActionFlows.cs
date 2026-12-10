using System.Security.Cryptography;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.ESPHome;

internal sealed class ESPHomeSetApiKeyActionFlow : IInstanceActionFlow
{
    internal const string StepIntro = "set-api-key-intro";
    internal const string StepForm = "set-api-key-form";
    internal const string FieldNode = "Node";
    internal const string FieldKey = "Key";

    private readonly ObjectStorageNodeKeyStore store;
    private readonly Action<string, bool> onKeyChanged;

    public ESPHomeSetApiKeyActionFlow(ObjectStorageNodeKeyStore store, Action<string, bool> onKeyChanged)
    {
        this.store = store;
        this.onKeyChanged = onKeyChanged;
    }

    public string ActionId => "set-api-key";

    public string Label => "Set node API encryption key";

    public ConfigFlowStep StartStep => ConfigFlowStep.InfoMessage(
        StepIntro,
        "Set a node API encryption key",
        "An ESPHome node configured with \"api: encryption: key:\" accepts only encrypted connections. " +
        "The plugin needs that node's key: the base64 value of \"key\" in the node's YAML. Find the node id " +
        "in the Observed devices view, where the node shows \"Encryption key required\". Continue to enter " +
        "the node id and its key.");

    public Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        CancellationToken cancellationToken) => stepId switch
    {
        StepIntro => Task.FromResult<ConfigFlowResult>(HandleIntro()),
        StepForm => HandleFormAsync(answers, context, cancellationToken),
        _ => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error($"Unknown action flow step '{stepId}'.")),
    };

    private static ConfigFlowResult.NextStep HandleIntro()
    {
        var nodeField = new PluginConfigField(
            FieldNode, "Node id", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "The node id from the Observed devices view: the node's MAC for a discovered node, the host for a static one.");

        var keyField = new PluginConfigField(
            FieldKey, "API encryption key (base64)", PluginConfigFieldType.Password,
            Required: true, Sensitive: true, DefaultValue: null,
            Description: "The 32-byte key from \"api: encryption: key:\" in the node's YAML, as base64 (44 characters).");

        return new ConfigFlowResult.NextStep(ConfigFlowStep.Form(
            StepForm, "Enter the node and its API encryption key", new[] { nodeField, keyField },
            description: "The key is stored encrypted and never shown again. The node reconnects with it at once."));
    }

    private async Task<ConfigFlowResult> HandleFormAsync(
        IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
    {
        var node = ESPHomeApiKeyInput.ReadNode(answers, FieldNode);
        if (node is null)
        {
            return new ConfigFlowResult.Retry("Enter the node id shown in the Observed devices view.");
        }

        var key = ESPHomeApiKeyInput.ParseKey(answers.TryGetValue(FieldKey, out var k) ? k?.ToString() : null);
        if (key is null)
        {
            return new ConfigFlowResult.Retry($"The key must be base64 that decodes to exactly {NoiseHandshake.PskLength} bytes.");
        }

        try
        {
            await store.SetKeyAsync(node, key, cancellationToken);
            await context.HostServices.AuditSink.WriteAsync(
                "ESPHomeApiKeySet", "Device", actorUserId: context.UserId, metadata: new { node }, cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            return new ConfigFlowResult.Error($"Saving the key failed: {ex.Message}");
        }

        onKeyChanged(node, false);
        return new ConfigFlowResult.Finish(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["Node"] = node,
            ["Description"] = $"API encryption key saved for {node}. The node reconnects with it now.",
        });
    }
}

internal sealed class ESPHomeRemoveApiKeyActionFlow : IInstanceActionFlow
{
    internal const string StepForm = "remove-api-key-form";
    internal const string FieldNode = "Node";

    private readonly ObjectStorageNodeKeyStore store;
    private readonly Action<string, bool> onKeyChanged;

    public ESPHomeRemoveApiKeyActionFlow(ObjectStorageNodeKeyStore store, Action<string, bool> onKeyChanged)
    {
        this.store = store;
        this.onKeyChanged = onKeyChanged;
    }

    public string ActionId => "remove-api-key";

    public string Label => "Remove node API encryption key";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form(
        StepForm, "Remove a node API encryption key",
        new[]
        {
            new PluginConfigField(
                FieldNode, "Node id", PluginConfigFieldType.Text,
                Required: true, Sensitive: false, DefaultValue: null,
                Description: "The node id whose stored API encryption key should be removed."),
        },
        description: "The stored key is deleted and the node's session is closed. It reconnects in plaintext unless it still requires encryption.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
    {
        var node = ESPHomeApiKeyInput.ReadNode(answers, FieldNode);
        if (node is null)
        {
            return new ConfigFlowResult.Retry("Enter the node id shown in the Observed devices view.");
        }

        try
        {
            await store.RemoveKeyAsync(node, cancellationToken);
            await context.HostServices.AuditSink.WriteAsync(
                "ESPHomeApiKeyRemoved", "Device", actorUserId: context.UserId, metadata: new { node }, cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            return new ConfigFlowResult.Error($"Removing the key failed: {ex.Message}");
        }

        onKeyChanged(node, true);
        return new ConfigFlowResult.Finish(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["Node"] = node,
            ["Description"] = $"API encryption key removed for {node}.",
        });
    }
}

internal static class ESPHomeApiKeyInput
{
    private const int MaxNodeIdLength = 253;

    public static string? ReadNode(IReadOnlyDictionary<string, object?> answers, string field)
    {
        var raw = answers.TryGetValue(field, out var value) ? value?.ToString()?.Trim() : null;
        return string.IsNullOrEmpty(raw) || raw.Length > MaxNodeIdLength ? null : raw;
    }

    public static byte[]? ParseKey(string? raw)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var buffer = new byte[NoiseHandshake.PskLength + 3];
        try
        {
            return Convert.TryFromBase64String(text, buffer, out var written) && written == NoiseHandshake.PskLength
                ? buffer[..written]
                : null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}
