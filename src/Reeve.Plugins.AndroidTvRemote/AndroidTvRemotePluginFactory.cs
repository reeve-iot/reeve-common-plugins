using System.Collections.Concurrent;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Plugins.AndroidTvRemote.Pairing;
using Reeve.Plugins.AndroidTvRemote.Protocol;

namespace Reeve.Plugins.AndroidTvRemote;

public sealed class AndroidTvRemotePluginFactory : IPluginFactory, IConfigFlowFactory, IRepairFlowFactory
{
    public const string TypeId = "androidtv-remote";

    internal const string DeviceStepId = "device";
    internal const string PairAgainField = "pairAgain";

    private readonly ConcurrentDictionary<Guid, WeakReference<AndroidTvRemotePlugin>> created = new();
    private readonly PairingDesk desk;

    public AndroidTvRemotePluginFactory() : this(new PairingDesk())
    {
    }

    internal AndroidTvRemotePluginFactory(PairingDesk desk)
    {
        this.desk = desk;
        RepairFlows = [new PairAgainFlow(desk, TellPairedAgainAsync)];
    }

    public string PluginTypeId => TypeId;
    public string DisplayName => "Android TV and Google TV";
    public string Description =>
        "Controls one Android TV or Google TV over the local network with the protocol of Google's remote control app: power, volume, " +
        "mute, apps and the keys of the remote control.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyList<string> RequestedPermissions { get; } = [PluginPermissions.Settings];
    public IReadOnlyCollection<IRepairFlow> RepairFlows { get; }

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers { get; } =
    [
        new PluginDiscoveryMatcher(
            Type: "mdns",
            Criteria: new Dictionary<string, string> { ["serviceType"] = "_androidtvremote2._tcp.local" },
            Prefill: new Dictionary<string, string> { [AndroidTvRemoteSettings.HostKey] = "$candidate.metadata.address" }),
    ];

    private static readonly PluginConfigField HostField = new(
        AndroidTvRemoteSettings.HostKey, "Address", PluginConfigFieldType.Text, true, false, null,
        "The IP address or name of the TV. Give it a fixed one in the router. Example: 192.0.2.20");

    private static readonly PluginConfigField CurrentAppField = new(
        AndroidTvRemoteSettings.CurrentAppKey, "Current app", PluginConfigFieldType.Boolean, false, false, "true",
        "Reads which app is open. Reeve then counts as a keyboard of the TV. Switch it off when the TV asks you to use the keyboard on a mobile device.");

    private static readonly PluginConfigField AppsField = new(
        AndroidTvRemoteSettings.AppsKey, "Apps", PluginConfigFieldType.LargeText, false, false, null,
        "The apps to offer as sources, one on each line: Name = package, Name = link or Name = package link. " +
        "Example: YouTube = com.google.android.youtube.tv https://www.youtube.com");

    private static readonly PluginConfigField AgainField = new(
        PairAgainField, "Pair again", PluginConfigFieldType.Boolean, false, false, "false",
        "Only when you edit the instance: pairs the TV again even though it is the same one.");

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema { get; } =
    [
        HostField,
        CurrentAppField,
        AppsField,
        new(AndroidTvRemoteSettings.DeviceIdKey, "Identifier", PluginConfigFieldType.Text, true, false, null, "Pairing fills it in."),
        new(AndroidTvRemoteSettings.NameKey, "Name", PluginConfigFieldType.Text, false, false, null, "The name of the TV, which pairing fills in."),
        new(AndroidTvRemoteSettings.ModelKey, "Model", PluginConfigFieldType.Text, false, false, null, "The model, which pairing fills in."),
        new(AndroidTvRemoteSettings.TvFingerprintKey, "Fingerprint of the TV", PluginConfigFieldType.Text, true, false, null,
            "Tells this TV from another one at the same address. Pairing fills it in."),
        new(AndroidTvRemoteSettings.CertificateKey, "Pairing", PluginConfigFieldType.Password, true, true, null,
            "The certificate and key Reeve proves itself with. Pairing fills it in."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
    {
        var plugin = new AndroidTvRemotePlugin(instanceId, config, host) { Ports = desk.Ports, Times = desk.Times };
        created[instanceId] = new WeakReference<AndroidTvRemotePlugin>(plugin);
        return plugin;
    }

    private async Task TellPairedAgainAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (created.TryGetValue(instanceId, out var known) && known.TryGetTarget(out var plugin))
            await plugin.TriggerResyncAsync(cancellationToken).ConfigureAwait(false);
    }

    public ConfigFlowStep? StartStep => DeviceStep("Turn the TV on and look at its screen. It will show a code.");

    private static ConfigFlowStep DeviceStep(string description) =>
        ConfigFlowStep.Form(DeviceStepId, "Android TV or Google TV", [HostField, CurrentAppField, AppsField, AgainField], description);

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(answers);
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            return stepId switch
            {
                DeviceStepId => await SubmitDeviceAsync(answers, context, ct).ConfigureAwait(false),
                PairingDesk.CodeStepId => await SubmitCodeAsync(answers, context, ct).ConfigureAwait(false),
                _ => new ConfigFlowResult.Error($"Unknown step '{stepId}'."),
            };
        }
        catch (Exception ex) when (ex is TvUnreachableException or TvForgotReeveException)
        {
            await desk.EndAsync(context.FlowId).ConfigureAwait(false);
            return stepId == DeviceStepId ? new ConfigFlowResult.Retry(ex.Message) : new ConfigFlowResult.NextStep(DeviceStep(ex.Message));
        }
    }

    public async ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) =>
        await desk.EndAsync(flowId).ConfigureAwait(false);

    private async Task<ConfigFlowResult> SubmitDeviceAsync(
        IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        await desk.EndAsync(context.FlowId).ConfigureAwait(false);
        var host = Answer(answers, AndroidTvRemoteSettings.HostKey);
        if (AndroidTvRemoteSettings.HostProblem(host) is { } problem) return new ConfigFlowResult.Retry(problem);
        if (AndroidTvRemoteSettings.ReadApps(Answer(answers, AndroidTvRemoteSettings.AppsKey), out var wrongApps) is null)
            return new ConfigFlowResult.Retry(wrongApps!);
        if (await KeptPairingAsync(host!, answers, context, ct).ConfigureAwait(false) is { } kept)
            return new ConfigFlowResult.Finish(Configuration(answers, kept));
        return await desk.ShowCodeAsync(context.FlowId, host!, null, ct).ConfigureAwait(false);
    }

    private async Task<PairedTv?> KeptPairingAsync(
        string host, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        if (bool.TryParse(Answer(answers, PairAgainField), out var again) && again) return null;
        if (!context.PriorStepAnswers.TryGetValue(OptionsFlow.PriorAnswersKey, out var current)
            || Answer(current, AndroidTvRemoteSettings.CertificateKey) != OptionsFlow.RedactedValue
            || Answer(current, AndroidTvRemoteSettings.DeviceIdKey) is not { } deviceId
            || Answer(current, AndroidTvRemoteSettings.TvFingerprintKey) is not { } fingerprint)
            return null;
        if (host != Answer(current, AndroidTvRemoteSettings.HostKey) && !await desk.IsAtAsync(host, fingerprint, ct).ConfigureAwait(false)) return null;
        return new PairedTv(
            OptionsFlow.RedactedValue, fingerprint, deviceId,
            Answer(current, AndroidTvRemoteSettings.NameKey), Answer(current, AndroidTvRemoteSettings.ModelKey));
    }

    private async Task<ConfigFlowResult> SubmitCodeAsync(
        IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        if (!context.PriorStepAnswers.TryGetValue(DeviceStepId, out var device) || Answer(device, AndroidTvRemoteSettings.HostKey) is not { } host)
            return new ConfigFlowResult.Error("The address of the TV was lost. Start again.");
        var readsApp = AndroidTvRemoteSettings.ReadsApp(Answer(device, AndroidTvRemoteSettings.CurrentAppKey));
        var outcome = await desk.EnterCodeAsync(context.FlowId, host, Answer(answers, PairingDesk.CodeField), readsApp, ct).ConfigureAwait(false);
        return outcome.Paired is { } paired ? new ConfigFlowResult.Finish(Configuration(device, paired)) : outcome.Answer!;
    }

    private static Dictionary<string, object?> Configuration(IReadOnlyDictionary<string, object?> device, PairedTv tv) => new(StringComparer.Ordinal)
    {
        [AndroidTvRemoteSettings.HostKey] = Answer(device, AndroidTvRemoteSettings.HostKey),
        [AndroidTvRemoteSettings.CurrentAppKey] = AndroidTvRemoteSettings.ReadsApp(Answer(device, AndroidTvRemoteSettings.CurrentAppKey)) ? "true" : "false",
        [AndroidTvRemoteSettings.AppsKey] = Answer(device, AndroidTvRemoteSettings.AppsKey) ?? "",
        [AndroidTvRemoteSettings.DeviceIdKey] = tv.DeviceId,
        [AndroidTvRemoteSettings.NameKey] = tv.Name ?? AndroidTvRemoteSettings.DefaultName,
        [AndroidTvRemoteSettings.ModelKey] = tv.Model ?? "",
        [AndroidTvRemoteSettings.TvFingerprintKey] = tv.TvFingerprint,
        [AndroidTvRemoteSettings.CertificateKey] = tv.Certificate,
    };

    private static string? Answer(IReadOnlyDictionary<string, object?> answers, string key) =>
        answers.GetValueOrDefault(key)?.ToString()?.Trim() is { Length: > 0 } text ? text : null;
}
