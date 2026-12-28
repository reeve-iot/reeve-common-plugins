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
        return await plugin.PairInTurnAsync(
            token => PairAsync(config, store, setupCode, context, token),
            new ConfigFlowResult.Error("This instance is being deleted, so it is not paired."),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<ConfigFlowResult> PairAsync(
        HomeKitConfig config, HomeKitPairingStore store, string setupCode, InstanceActionContext context, CancellationToken cancellationToken)
    {
        var unconfirmedKey = new UnconfirmedKey(store);
        try
        {
            if (await store.LoadAsync(cancellationToken).ConfigureAwait(false) is { } existing)
            {
                return new ConfigFlowResult.Error(existing.IsConfirmed
                    ? "This instance is already paired. Run the Unpair action first."
                    : HomeKitControllerPlugin.UnfinishedPairingMessage);
            }

            var endpoint = await plugin.EndpointResolver.ResolveAsync(config, accessoryPairingId: null, cancellationToken).ConfigureAwait(false);
            var pairing = await plugin.Connector.PairAsync(endpoint, setupCode, Guid.NewGuid().ToString(), unconfirmedKey.KeepAsync, cancellationToken)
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
        catch (HapPairingException ex)
        {
            await unconfirmedKey.DiscardAsync().ConfigureAwait(false);
            return ex.Error == HapPairingError.Authentication
                ? new ConfigFlowResult.Retry("The accessory did not accept the setup code. Check it and try again.")
                : new ConfigFlowResult.Error($"Pairing failed: {ex.Message}");
        }
        catch (HapPairingUnconfirmedException ex)
        {
            plugin.NotifyPairingChanged();
            return new ConfigFlowResult.Error(
                $"The accessory did not confirm the pairing: {ex.Message} It may hold the pairing now. " +
                "Run the Unpair accessory action to withdraw it, then pair again.");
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
                "Run the Unpair accessory action to withdraw the pairing, then pair again.";
        }
    }
}

internal sealed class UnconfirmedKey(HomeKitPairingStore store)
{
    private bool kept;

    public async Task KeepAsync(HapPairing unconfirmed)
    {
        await store.SaveAsync(unconfirmed, CancellationToken.None).ConfigureAwait(false);
        kept = true;
    }

    public Task DiscardAsync() => kept ? store.DeleteAsync(CancellationToken.None) : Task.CompletedTask;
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
            var (pairing, unreadable) = await LoadAsync(store, forget, cancellationToken).ConfigureAwait(false);
            if (pairing is null && !unreadable)
            {
                return new ConfigFlowResult.Error("This instance is not paired.");
            }

            var problem = pairing is null
                ? "The stored pairing could not be read."
                : await WithdrawAsync(config, pairing, cancellationToken).ConfigureAwait(false);
            if (problem is not null && !forget)
            {
                return new ConfigFlowResult.Error(problem);
            }

            var removedOnAccessory = problem is null;
            await store.DeleteAsync(CancellationToken.None).ConfigureAwait(false);
            plugin.NotifyPairingChanged();
            await context.HostServices.AuditSink.WriteAsync(
                "HomeKitAccessoryUnpaired", "PluginInstance", actorUserId: context.UserId,
                metadata: new { accessory = pairing?.AccessoryPairingId, removedOnAccessory }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return new ConfigFlowResult.Finish(new Dictionary<string, object?>
            {
                ["Success"] = true,
                ["Description"] = removedOnAccessory
                    ? "The accessory no longer holds the pairing, and the stored keys were deleted."
                    : "The stored keys were deleted. The accessory may still hold the pairing; it then needs a factory reset before it can be paired again.",
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ConfigFlowResult.Error($"Unpairing failed: {ex.Message}");
        }
    }

    private static async Task<(HapPairing? Pairing, bool Unreadable)> LoadAsync(
        HomeKitPairingStore store, bool forget, CancellationToken cancellationToken)
    {
        try
        {
            return (await store.LoadAsync(cancellationToken).ConfigureAwait(false), false);
        }
        catch (InvalidOperationException) when (forget)
        {
            return (null, true);
        }
    }

    private async Task<string?> WithdrawAsync(HomeKitConfig config, HapPairing pairing, CancellationToken cancellationToken)
    {
        try
        {
            await plugin.WithdrawAsync(config, pairing, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (HapPairingException ex) when (!pairing.IsConfirmed && ex.Error == HapPairingError.Authentication)
        {
            return $"What answers at {config.Host} does not know the unfinished pairing. Either another accessory has this address now, " +
                "or the accessory never took the pairing. Nothing was changed. Check the address first. If it is right, tick Forget to delete " +
                "the stored key; an accessory that did take the pairing then needs a reset before it can be paired again.";
        }
        catch (HapOtherAccessoryException ex)
        {
            return $"{ex.Message} Nothing was changed.";
        }
        catch (HapRemovalUnconfirmedException ex)
        {
            return $"The accessory did not confirm the removal: {ex.Message} The pairing may have been removed. Run this action again; " +
                "if the accessory then no longer accepts the pairing, tick Forget to delete the stored keys.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"The pairing could not be removed from the accessory: {ex.Message} " +
                "Nothing was changed. Forget deletes the stored keys anyway; the accessory may then need a factory reset before it can be paired again.";
        }
    }
}
