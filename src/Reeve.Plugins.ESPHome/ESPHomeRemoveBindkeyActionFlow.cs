using System.Text.RegularExpressions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.ESPHome;

internal sealed partial class ESPHomeRemoveBindkeyActionFlow : IInstanceActionFlow
{
    internal const string StepForm = "remove-bindkey-form";
    internal const string FieldMac = "Mac";

    [GeneratedRegex("^([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MacRegex();

    private readonly ObjectStorageBindkeyStore store;

    public ESPHomeRemoveBindkeyActionFlow(ObjectStorageBindkeyStore store) => this.store = store;

    public string ActionId => "remove-bindkey";

    public string Label => "Remove device bindkey";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form(
        StepForm, "Remove a device bindkey",
        new[]
        {
            new PluginConfigField(
                FieldMac, "Device MAC address", PluginConfigFieldType.Text,
                Required: true, Sensitive: false, DefaultValue: null,
                Description: "The BLE MAC address whose stored bindkey should be removed (e.g. AA:BB:CC:DD:EE:FF)."),
        },
        description: "The stored bindkey for this device will be deleted; its encrypted readings stop decoding.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
    {
        var macRaw = answers.TryGetValue(FieldMac, out var m) ? m?.ToString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(macRaw) || !MacRegex().IsMatch(macRaw))
        {
            return new ConfigFlowResult.Retry("Enter a valid device MAC address (six colon-separated hex bytes, e.g. AA:BB:CC:DD:EE:FF).");
        }

        var mac = macRaw.ToUpperInvariant();
        try
        {
            await store.RemoveBindkeyAsync(mac, cancellationToken);
            await context.HostServices.AuditSink.WriteAsync(
                "ESPHomeBleBindkeyRemoved", "Device", actorUserId: context.UserId, metadata: new { mac }, cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            return new ConfigFlowResult.Error($"Removing the bindkey failed: {ex.Message}");
        }

        return new ConfigFlowResult.Finish(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["Mac"] = mac,
            ["Description"] = $"Bindkey removed for {mac}.",
        });
    }
}
