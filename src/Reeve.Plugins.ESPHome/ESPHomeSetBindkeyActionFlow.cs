using System.Text.RegularExpressions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.ESPHome;

internal sealed partial class ESPHomeSetBindkeyActionFlow : IInstanceActionFlow
{
    internal const string StepIntro = "set-bindkey-intro";
    internal const string StepForm = "set-bindkey-form";
    internal const string FieldMac = "Mac";
    internal const string FieldBindkey = "Bindkey";

    [GeneratedRegex("^([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MacRegex();

    [GeneratedRegex("^[0-9A-Fa-f]{32}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BindkeyRegex();

    private readonly ObjectStorageBindkeyStore store;

    public ESPHomeSetBindkeyActionFlow(ObjectStorageBindkeyStore store) => this.store = store;

    public string ActionId => "set-bindkey";

    public string Label => "Set device bindkey";

    public ConfigFlowStep StartStep => ConfigFlowStep.InfoMessage(
        StepIntro,
        "Set a device bindkey",
        "Encrypted BLE sensors (e.g. Xiaomi LYWSD03MMC thermometers) broadcast their temperature and " +
        "humidity encrypted. To decode them through the ESPHome Bluetooth proxy, the plugin needs the " +
        "device's 16-byte AES \"bindkey\", which you obtain from the Xiaomi cloud (e.g. the " +
        "Xiaomi-cloud-tokens-extractor). Continue to enter the device MAC address and its bindkey.");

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
        var macField = new PluginConfigField(
            FieldMac, "Device MAC address", PluginConfigFieldType.Text,
            Required: true, Sensitive: false, DefaultValue: null,
            Description: "The BLE MAC address, six colon-separated hex bytes (e.g. AA:BB:CC:DD:EE:FF).");

        var bindkeyField = new PluginConfigField(
            FieldBindkey, "Bindkey (32 hex characters)", PluginConfigFieldType.Password,
            Required: true, Sensitive: true, DefaultValue: null,
            Description: "The device's 16-byte AES bindkey as 32 hexadecimal characters.");

        return new ConfigFlowResult.NextStep(ConfigFlowStep.Form(
            StepForm, "Enter the device and its bindkey", new[] { macField, bindkeyField },
            description: "Provide the device MAC and its bindkey. The key is stored encrypted and never shown again."));
    }

    private async Task<ConfigFlowResult> HandleFormAsync(
        IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken ct)
    {
        var macRaw = answers.TryGetValue(FieldMac, out var m) ? m?.ToString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(macRaw) || !MacRegex().IsMatch(macRaw))
        {
            return new ConfigFlowResult.Retry("Enter a valid device MAC address (six colon-separated hex bytes, e.g. AA:BB:CC:DD:EE:FF).");
        }

        var bindkeyRaw = answers.TryGetValue(FieldBindkey, out var bk) ? bk?.ToString()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(bindkeyRaw) || !BindkeyRegex().IsMatch(bindkeyRaw))
        {
            return new ConfigFlowResult.Retry("The bindkey must be exactly 32 hexadecimal characters (16 bytes).");
        }

        var mac = macRaw.ToUpperInvariant();
        var keyBytes = Convert.FromHexString(bindkeyRaw.ToLowerInvariant());

        try
        {
            await store.SetBindkeyAsync(mac, keyBytes, ct);
            await context.HostServices.AuditSink.WriteAsync(
                "ESPHomeBleBindkeySet", "Device", actorUserId: context.UserId, metadata: new { mac }, cancellationToken: ct);
        }
        catch (Exception ex)
        {
            return new ConfigFlowResult.Error($"Saving the bindkey failed: {ex.Message}");
        }

        return new ConfigFlowResult.Finish(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["Mac"] = mac,
            ["Description"] = $"Bindkey saved for {mac}. Encrypted readings will decode on the next advertisement.",
        });
    }
}
