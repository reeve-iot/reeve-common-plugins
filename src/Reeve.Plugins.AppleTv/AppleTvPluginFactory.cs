using System.Globalization;
using AppleTvControlLibrary.Auth;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Plugins.AppleTv.Links;
using Reeve.Plugins.AppleTv.Pairing;

namespace Reeve.Plugins.AppleTv;

public sealed class AppleTvPluginFactory : IPluginFactory, IConfigFlowFactory
{
    public const string TypeId = "apple-tv";

    internal const string DeviceStepId = "device";
    internal const string CompanionPinStepId = "companionPin";
    internal const string AirPlayPinStepId = "airPlayPin";
    internal const string PinField = "pin";

    private const string FlowLost =
        "This Reeve process does not know the pairing any more: it expired, or another replica started it. Start again.";

    private const string CompanionStays =
        "The remote control was paired already, and Reeve stays listed on the Apple TV under Settings, Remotes and Devices. Remove it there if you do not pair again.";

    private static readonly PairingFlows SharedFlows = new();

    internal PairingFlows Flows { get; init; } = SharedFlows;

    internal IAppleTvPairer Pairer { get; init; } = new AppleTvPairer();

    public string PluginTypeId => TypeId;
    public string DisplayName => "Apple TV";
    public string Description =>
        "Controls one Apple TV (HD or 4K with tvOS 15 or later) over the local network: power, apps, playback, volume and " +
        "the keys of the remote, and reports what is playing.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyList<string> RequestedPermissions { get; } = [];

    private static readonly PluginConfigField HostField = new(
        AppleTvSettings.HostKey, "Address", PluginConfigFieldType.Text, true, false, null,
        "The IPv4 address or name of the Apple TV. Give it a fixed one in the router. Example: 192.0.2.20");

    private static readonly PluginConfigField NowPlayingField = new(
        AppleTvSettings.NowPlayingKey, "Now playing", PluginConfigFieldType.Boolean, false, false, "true",
        "Pairs AirPlay as well, with a second PIN. Without it Reeve does not see what is playing.");

    private static readonly PluginConfigField CompanionPortField = new(
        AppleTvSettings.CompanionPortKey, "Companion port", PluginConfigFieldType.Integer, false, false, null,
        "Leave it empty: the Apple TV tells the port over mDNS, and it can change. Set it only when mDNS queries on UDP port 5353 do not reach the Apple TV.");

    private static readonly PluginConfigField AirPlayPortField = new(
        AppleTvSettings.AirPlayPortKey, "AirPlay port", PluginConfigFieldType.Integer, false, false, null,
        "Leave it empty for 7000.");

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema { get; } =
    [
        HostField,
        NowPlayingField,
        CompanionPortField,
        AirPlayPortField,
        new(AppleTvSettings.DeviceIdKey, "Identifier", PluginConfigFieldType.Text, true, false, null, "Pairing fills it in."),
        new(AppleTvSettings.NameKey, "Name", PluginConfigFieldType.Text, false, false, null, "The name of the Apple TV, which pairing fills in."),
        new(AppleTvSettings.CompanionCredentialsKey, "Companion pairing", PluginConfigFieldType.Password, true, true, null, "Pairing fills it in."),
        new(AppleTvSettings.AirPlayCredentialsKey, "AirPlay pairing", PluginConfigFieldType.Password, false, true, null, "Pairing fills it in."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new AppleTvPlugin(instanceId, config, host);

    public ConfigFlowStep? StartStep => DeviceStep("Wake the Apple TV and look at its screen. It will show a PIN.");

    private static ConfigFlowStep DeviceStep(string description) =>
        ConfigFlowStep.Form(DeviceStepId, "Apple TV", [HostField, NowPlayingField, CompanionPortField, AirPlayPortField], description);

    private static ConfigFlowStep PinStep(string stepId, string description) =>
        ConfigFlowStep.Form(stepId, stepId == CompanionPinStepId ? "PIN for the remote control" : "PIN for AirPlay",
            [new PluginConfigField(PinField, "PIN", PluginConfigFieldType.Text, true, false, null, "The four digits on the screen of the Apple TV.")],
            description);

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
                CompanionPinStepId or AirPlayPinStepId => await SubmitPinAsync(stepId, answers, context, ct).ConfigureAwait(false),
                _ => new ConfigFlowResult.Error($"Unknown Apple TV config-flow step '{stepId}'."),
            };
        }
        catch (AppleTvUnreachableException ex) when (stepId == DeviceStepId)
        {
            return new ConfigFlowResult.Retry(ex.Message);
        }
        catch (AppleTvUnreachableException ex)
        {
            var companionPaired = stepId == AirPlayPinStepId || Flows.Find(context.FlowId)?.CompanionCredentials is not null;
            await Flows.EndAsync(context.FlowId).ConfigureAwait(false);
            return new ConfigFlowResult.NextStep(DeviceStep(companionPaired ? $"{ex.Message} {CompanionStays}" : ex.Message));
        }
    }

    public async ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) =>
        await Flows.EndAsync(flowId).ConfigureAwait(false);

    private async Task<ConfigFlowResult> SubmitDeviceAsync(
        IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        await Flows.EndAsync(context.FlowId).ConfigureAwait(false);
        var host = Answer(answers, AppleTvSettings.HostKey);
        if (AppleTvSettings.HostProblem(host) is { } problem) return new ConfigFlowResult.Retry(problem);
        if (!AppleTvSettings.TryParsePort(Answer(answers, AppleTvSettings.CompanionPortKey), out var companionPort)
            || !AppleTvSettings.TryParsePort(Answer(answers, AppleTvSettings.AirPlayPortKey), out var airPlayPort))
            return new ConfigFlowResult.Retry("A port has to be a number from 1 to 65535, or empty.");

        var (port, name) = companionPort is { } typed
            ? (typed, AppleTvSettings.DefaultName)
            : await Pairer.FindAsync(host!, ct).ConfigureAwait(false);
        var flow = new PairingFlow(host!, port, airPlayPort ?? AppleTvSettings.DefaultAirPlayPort, name);
        await flow.StartCompanionAsync(Pairer, ct).ConfigureAwait(false);
        Flows.Add(context.FlowId, flow);
        return new ConfigFlowResult.NextStep(PinStep(CompanionPinStepId, "The Apple TV shows a PIN on its screen. Enter it here."));
    }

    private async Task<ConfigFlowResult> SubmitPinAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        if (Flows.Find(context.FlowId) is not { } flow || !context.PriorStepAnswers.TryGetValue(DeviceStepId, out var device))
            return new ConfigFlowResult.Error(stepId == AirPlayPinStepId ? $"{FlowLost} {CompanionStays}" : FlowLost);
        var text = Answer(answers, PinField);
        if (text is not { Length: 4 } || !text.All(char.IsAsciiDigit)) return new ConfigFlowResult.Retry("The PIN has four digits.");
        if (text[0] == '0')
            return await ShowNewPinAsync(stepId, flow, "Pairing does not work with a PIN that starts with 0.", ct).ConfigureAwait(false);

        HapCredentials credentials;
        try
        {
            credentials = await flow.FinishAsync(int.Parse(text, CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        }
        catch (AuthenticationException)
        {
            return await ShowNewPinAsync(stepId, flow, "The Apple TV did not accept the PIN.", ct).ConfigureAwait(false);
        }

        if (stepId == CompanionPinStepId && WantsNowPlaying(device))
        {
            await flow.StartAirPlayAsync(Pairer, ct).ConfigureAwait(false);
            return new ConfigFlowResult.NextStep(PinStep(AirPlayPinStepId, "The Apple TV shows a second PIN, for AirPlay. Enter it here."));
        }

        await Flows.EndAsync(context.FlowId).ConfigureAwait(false);
        return new ConfigFlowResult.Finish(Configuration(flow, device, stepId == AirPlayPinStepId ? credentials : null));
    }

    private async Task<ConfigFlowResult> ShowNewPinAsync(string stepId, PairingFlow flow, string reason, CancellationToken ct)
    {
        if (stepId == CompanionPinStepId) await flow.StartCompanionAsync(Pairer, ct).ConfigureAwait(false);
        else await flow.StartAirPlayAsync(Pairer, ct).ConfigureAwait(false);
        return new ConfigFlowResult.NextStep(PinStep(stepId, $"{reason} The Apple TV shows a new one. Enter the new PIN."));
    }

    private static Dictionary<string, object?> Configuration(
        PairingFlow flow, IReadOnlyDictionary<string, object?> device, HapCredentials? airPlay) => new(StringComparer.Ordinal)
        {
            [AppleTvSettings.HostKey] = flow.Host,
            [AppleTvSettings.NowPlayingKey] = airPlay is null ? "false" : "true",
            [AppleTvSettings.CompanionPortKey] = Answer(device, AppleTvSettings.CompanionPortKey) ?? "",
            [AppleTvSettings.AirPlayPortKey] = Answer(device, AppleTvSettings.AirPlayPortKey) ?? "",
            [AppleTvSettings.DeviceIdKey] = CompanionHandshake.DeviceIdOf(flow.CompanionCredentials!),
            [AppleTvSettings.NameKey] = flow.Name,
            [AppleTvSettings.CompanionCredentialsKey] = flow.CompanionCredentials!.ToString(),
            [AppleTvSettings.AirPlayCredentialsKey] = airPlay?.ToString() ?? "",
        };

    private static bool WantsNowPlaying(IReadOnlyDictionary<string, object?> device) =>
        !bool.TryParse(Answer(device, AppleTvSettings.NowPlayingKey), out var wanted) || wanted;

    private static string? Answer(IReadOnlyDictionary<string, object?> answers, string key) =>
        answers.GetValueOrDefault(key)?.ToString()?.Trim() is { Length: > 0 } text ? text : null;
}
