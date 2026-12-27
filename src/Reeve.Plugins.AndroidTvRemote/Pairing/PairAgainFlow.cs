using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Plugins.AndroidTvRemote.Protocol;

namespace Reeve.Plugins.AndroidTvRemote.Pairing;

internal sealed class PairAgainFlow(PairingDesk desk, Func<Guid, CancellationToken, Task> pairedAgain) : IRepairFlow
{
    public const string FlowId = "pair-again";
    public const string BeginStepId = "begin";

    internal const string NeedsSettings =
        "Reeve cannot save the new pairing without the settings permission of this plugin. Edit the instance and pair the TV there.";

    public string RepairFlowId => FlowId;

    public ConfigFlowStep StartStep { get; } = Begin("Turn the TV on and look at its screen. It will show a code.");

    private static ConfigFlowStep Begin(string text) => ConfigFlowStep.InfoMessage(BeginStepId, "Pair the TV again", text);

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, RepairFlowContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(answers);
        ArgumentNullException.ThrowIfNull(context);
        if (context.HostServices.TryGet<ISettingsStoreAccess>() is not { } access) return new ConfigFlowResult.Error(NeedsSettings);
        var saved = await access.WithSettingsStoreAsync(
            (store, ct) => store.GetInstanceConfigAsync(context.PluginInstanceId, ct), cancellationToken).ConfigureAwait(false);
        var host = saved.GetValueOrDefault(AndroidTvRemoteSettings.HostKey)?.Trim();
        var fingerprint = saved.GetValueOrDefault(AndroidTvRemoteSettings.TvFingerprintKey);
        if (AndroidTvRemoteSettings.HostProblem(host) is not null || string.IsNullOrWhiteSpace(fingerprint))
            return new ConfigFlowResult.Error("The configuration of the instance is damaged. Edit the instance and pair the TV there.");

        var pairingId = $"{FlowId}:{context.FlowId}";
        try
        {
            return stepId switch
            {
                BeginStepId => await BeginAsync(pairingId, host!, fingerprint, cancellationToken).ConfigureAwait(false),
                PairingDesk.CodeStepId => await FinishAsync(pairingId, host!, answers, saved, access, context, cancellationToken).ConfigureAwait(false),
                _ => new ConfigFlowResult.Error($"Unknown step '{stepId}'."),
            };
        }
        catch (Exception ex) when (ex is TvUnreachableException or TvForgotReeveException)
        {
            await desk.EndAsync(pairingId).ConfigureAwait(false);
            return stepId == BeginStepId ? new ConfigFlowResult.Retry(ex.Message) : new ConfigFlowResult.NextStep(Begin(ex.Message));
        }
    }

    private async Task<ConfigFlowResult> BeginAsync(string pairingId, string host, string fingerprint, CancellationToken cancellationToken) =>
        await desk.IsAtAsync(host, fingerprint, cancellationToken).ConfigureAwait(false)
            ? await desk.ShowCodeAsync(pairingId, host, null, cancellationToken).ConfigureAwait(false)
            : new ConfigFlowResult.Error(OtherTv(host));

    private async Task<ConfigFlowResult> FinishAsync(
        string pairingId, string host, IReadOnlyDictionary<string, object?> answers, IReadOnlyDictionary<string, string> saved,
        ISettingsStoreAccess access, RepairFlowContext context, CancellationToken cancellationToken)
    {
        var readsApp = AndroidTvRemoteSettings.ReadsApp(saved.GetValueOrDefault(AndroidTvRemoteSettings.CurrentAppKey));
        var entered = answers.GetValueOrDefault(PairingDesk.CodeField)?.ToString();
        var outcome = await desk.EnterCodeAsync(pairingId, host, entered, readsApp, cancellationToken).ConfigureAwait(false);
        if (outcome.Paired is not { } paired) return outcome.Answer!;
        if (paired.TvFingerprint != saved[AndroidTvRemoteSettings.TvFingerprintKey]) return new ConfigFlowResult.Error(OtherTv(host));

        await access.WithSettingsStoreAsync(async (store, ct) =>
        {
            var config = new Dictionary<string, string>(
                await store.GetInstanceConfigAsync(context.PluginInstanceId, ct).ConfigureAwait(false), StringComparer.Ordinal)
            {
                [AndroidTvRemoteSettings.CertificateKey] = paired.Certificate,
            };
            await store.SaveInstanceConfigAsync(
                context.PluginInstanceId, config, [AndroidTvRemoteSettings.CertificateKey], desk.Clock.GetUtcNow(), ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        await context.HostServices.IssueRegistry.ClearIssueAsync(AndroidTvRemotePlugin.PairingRefusedIssue, cancellationToken).ConfigureAwait(false);
        await pairedAgain(context.PluginInstanceId, cancellationToken).ConfigureAwait(false);
        return new ConfigFlowResult.Finish([]);
    }

    private static string OtherTv(string host) =>
        $"The device at {host} is not the TV this instance is paired with, so nothing was changed. Give the TV its address back in the router. " +
        "When the TV was reset or replaced, edit the instance and pair it there.";
}
