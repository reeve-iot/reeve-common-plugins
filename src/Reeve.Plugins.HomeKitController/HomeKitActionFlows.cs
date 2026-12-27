using System.Text.RegularExpressions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController;

internal sealed partial class HomeKitPairActionFlow(HomeKitControllerPlugin plugin) : IInstanceActionFlow
{
    internal const string StepForm = "pair-form";
    internal const string FieldSetupCode = "SetupCode";

    [GeneratedRegex(@"^(\d{3})-?(\d{2})-?(\d{3})$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SetupCodeRegex();

    public string ActionId => "pair";

    public string Label => "Pair accessory";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form(
        StepForm, "Pair the accessory",
        [
            new PluginConfigField(FieldSetupCode, "Setup code", PluginConfigFieldType.Password,
                Required: true, Sensitive: true, DefaultValue: null,
                Description: "The eight-digit HomeKit code printed on the accessory or shown by it, e.g. 123-45-678."),
        ],
        description: "The accessory must not be paired with another controller. The code is used once and is not stored.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
    {
        if (plugin.Config is not { } config || plugin.Store is not { } store)
        {
            return new ConfigFlowResult.Error($"The plugin is not configured: {plugin.ConfigError}");
        }

        var match = SetupCodeRegex().Match(answers.TryGetValue(FieldSetupCode, out var raw) ? raw?.ToString()?.Trim() ?? "" : "");
        if (!match.Success)
        {
            return new ConfigFlowResult.Retry("Enter the eight-digit setup code, e.g. 123-45-678.");
        }

        var setupCode = $"{match.Groups[1].Value}-{match.Groups[2].Value}-{match.Groups[3].Value}";
        try
        {
            if (await store.LoadAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                return new ConfigFlowResult.Error("This instance is already paired. Run the Unpair action first.");
            }

            var endpoint = await plugin.EndpointResolver.ResolveAsync(config, accessoryPairingId: null, cancellationToken).ConfigureAwait(false);
            var pairing = await plugin.Connector.PairAsync(endpoint, setupCode, Guid.NewGuid().ToString(), cancellationToken)
                .ConfigureAwait(false);
            if (await TryStoreAsync(store, pairing).ConfigureAwait(false) is { } problem)
            {
                return new ConfigFlowResult.Error(problem);
            }

            plugin.NotifyPairingChanged();
            await context.HostServices.AuditSink.WriteAsync(
                "HomeKitAccessoryPaired", "PluginInstance", actorUserId: context.UserId,
                metadata: new { accessory = pairing.AccessoryPairingId }, cancellationToken: cancellationToken).ConfigureAwait(false);

            return new ConfigFlowResult.Finish(new Dictionary<string, object?>
            {
                ["Success"] = true,
                ["Description"] = $"Paired with accessory {pairing.AccessoryPairingId}. Its devices appear within a few seconds.",
            });
        }
        catch (HapPairingException ex) when (ex.Error == HapPairingError.Authentication)
        {
            return new ConfigFlowResult.Retry("The accessory did not accept the setup code. Check it and try again.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ConfigFlowResult.Error($"Pairing failed: {ex.Message}");
        }
    }

    private static async Task<string?> TryStoreAsync(HomeKitPairingStore store, HapPairing pairing)
    {
        try
        {
            await store.SaveAsync(pairing, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return $"The accessory accepted the pairing, but its keys could not be stored: {ex.Message} " +
                "Reset the accessory's HomeKit pairing before pairing again.";
        }
    }
}

internal sealed class HomeKitUnpairActionFlow(HomeKitControllerPlugin plugin) : IInstanceActionFlow
{
    internal const string StepForm = "unpair-form";
    internal const string FieldForget = "Forget";

    public string ActionId => "unpair";

    public string Label => "Unpair accessory";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form(
        StepForm, "Unpair the accessory",
        [
            new PluginConfigField(FieldForget, "Forget even if the accessory cannot be reached", PluginConfigFieldType.Boolean,
                Required: false, Sensitive: false, DefaultValue: "false",
                Description: "Deletes the stored keys although the accessory was not told. The accessory then needs a factory reset before it can be paired again."),
        ],
        description: "Removes this pairing from the accessory, deletes the stored keys and removes the accessory's devices from Reeve.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
    {
        if (plugin.Config is not { } config || plugin.Store is not { } store)
        {
            return new ConfigFlowResult.Error($"The plugin is not configured: {plugin.ConfigError}");
        }

        var forget = answers.TryGetValue(FieldForget, out var raw) && bool.TryParse(raw?.ToString(), out var parsed) && parsed;
        try
        {
            var pairing = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (pairing is null)
            {
                return new ConfigFlowResult.Error("This instance is not paired.");
            }

            var removedOnAccessory = true;
            try
            {
                var endpoint = await plugin.EndpointResolver.ResolveAsync(config, pairing.AccessoryPairingId, cancellationToken)
                    .ConfigureAwait(false);
                await using var session = await plugin.Connector.ConnectAsync(endpoint, pairing, cancellationToken).ConfigureAwait(false);
                await session.RemovePairingAsync(pairing.ControllerPairingId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!forget)
                {
                    return new ConfigFlowResult.Error(
                        $"The pairing could not be removed from the accessory: {ex.Message} " +
                        "Nothing was changed. Tick Forget to delete the stored keys anyway.");
                }

                removedOnAccessory = false;
            }

            await store.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
            plugin.NotifyPairingChanged();
            await context.HostServices.AuditSink.WriteAsync(
                "HomeKitAccessoryUnpaired", "PluginInstance", actorUserId: context.UserId,
                metadata: new { accessory = pairing.AccessoryPairingId, removedOnAccessory }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return new ConfigFlowResult.Finish(new Dictionary<string, object?>
            {
                ["Success"] = true,
                ["Description"] = removedOnAccessory
                    ? "The pairing was removed from the accessory and the stored keys were deleted."
                    : "The stored keys were deleted. The accessory still holds the pairing and needs a factory reset before it can be paired again.",
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ConfigFlowResult.Error($"Unpairing failed: {ex.Message}");
        }
    }
}
