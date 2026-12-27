using System.Globalization;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Plugins.Broadlink.Codes;

namespace Reeve.Plugins.Broadlink.Actions;

internal sealed class BroadlinkLearnActionFlow(BroadlinkPlugin plugin) : IInstanceActionFlow
{
    internal const string StepForm = "learn-form";
    internal const string StepHold = "learn-hold";
    internal const string StepPress = "learn-press";
    internal const string FieldName = "Name";
    internal const string FieldKind = "Kind";
    internal const string FieldFrequency = "Frequency";
    internal const string KindInfrared = "ir";
    internal const string KindRadio = "rf";
    internal const string FrequencySweep = "sweep";

    private static readonly string[] Frequencies = ["433.92", "315"];

    public string ActionId => "learn-code";

    public string Label => "Learn a code";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form(
        StepForm,
        "Learn a code",
        [
            new PluginConfigField(FieldName, "Code name", PluginConfigFieldType.Text,
                Required: true, Sensitive: false, DefaultValue: null,
                Description: "Up to 64 letters, digits, spaces, dots, dashes and underscores, such as tv.power."),
            new PluginConfigField(FieldKind, "Signal", PluginConfigFieldType.Select,
                Required: true, Sensitive: false, DefaultValue: KindInfrared,
                Description: "Radio codes need an RM pro or RM4 pro.")
            {
                Options =
                [
                    new PluginConfigFieldOption(KindInfrared, "Infrared"),
                    new PluginConfigFieldOption(KindRadio, "Radio"),
                ],
            },
            new PluginConfigField(FieldFrequency, "Radio frequency", PluginConfigFieldType.Select,
                Required: true, Sensitive: false, DefaultValue: FrequencySweep,
                Description: "Used for radio codes only. Sweep finds the frequency while you hold the button; choose a fixed one when your remote sends only short bursts.")
            {
                Options =
                [
                    new PluginConfigFieldOption(FrequencySweep, "Sweep"),
                    new PluginConfigFieldOption(Frequencies[0], "433.92 MHz"),
                    new PluginConfigFieldOption(Frequencies[1], "315 MHz"),
                ],
            },
        ],
        description: "The remote listens for a button of your original remote control and stores what it hears under this name.");

    public Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context,
        CancellationToken cancellationToken) => stepId switch
    {
        StepForm => StartAsync(answers, cancellationToken),
        StepHold => HoldAsync(cancellationToken),
        StepPress => PressAsync(context, cancellationToken),
        _ => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error($"Unknown action flow step '{stepId}'.")),
    };

    public async ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
    {
        try
        {
            await plugin.RunInternalAsync(BroadlinkRawCommand.LearnCancel(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    private async Task<ConfigFlowResult> StartAsync(IReadOnlyDictionary<string, object?> answers, CancellationToken ct)
    {
        if (ReadRequest(answers) is not { } request)
        {
            return new ConfigFlowResult.Retry(
                "Enter a code name of up to 64 letters, digits, spaces, dots, dashes and underscores, and choose the signal and frequency from the lists.");
        }

        var failure = await TryAsync(BroadlinkRawCommand.LearnStart(request.Name, request.Radio, request.Megahertz), ct)
            .ConfigureAwait(false);
        if (failure is not null)
        {
            return new ConfigFlowResult.Retry(failure);
        }

        return new ConfigFlowResult.NextStep(request is { Radio: true, Megahertz: null }
            ? ConfigFlowStep.InfoMessage(
                StepHold, "Hold the button",
                "Point your remote control at the Broadlink remote, press the button and keep holding it, then continue.")
            : PressStep("Point your remote control at the Broadlink remote, press the button once, then continue."));
    }

    private async Task<ConfigFlowResult> HoldAsync(CancellationToken ct)
    {
        var failure = await TryAsync(BroadlinkRawCommand.LearnSweepCheck(), ct).ConfigureAwait(false);
        return failure is not null
            ? new ConfigFlowResult.Retry(failure)
            : new ConfigFlowResult.NextStep(PressStep("The frequency was found. Release the button, press it once briefly, then continue."));
    }

    private async Task<ConfigFlowResult> PressAsync(InstanceActionContext context, CancellationToken ct)
    {
        if (!context.PriorStepAnswers.TryGetValue(StepForm, out var form) || ReadRequest(form) is not { } request)
        {
            return new ConfigFlowResult.Error("The code name of this flow is no longer known. Start the action again.");
        }

        var failure = await TryAsync(BroadlinkRawCommand.LearnCapture(request.Name, request.Radio), ct).ConfigureAwait(false);
        if (failure is not null)
        {
            return new ConfigFlowResult.Retry(failure);
        }

        await context.HostServices.AuditSink.WriteAsync(
            "BroadlinkCodeLearned", "PluginInstance", actorUserId: context.UserId, metadata: new CodeAudit(request.Name),
            cancellationToken: ct).ConfigureAwait(false);
        return new ConfigFlowResult.Finish(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["Description"] = $"The code '{request.Name}' is stored. Send it by writing its name to the remote's 'Send learned code' property.",
        });
    }

    private async Task<string?> TryAsync(BroadlinkRawCommand command, CancellationToken ct)
    {
        try
        {
            await plugin.RunInternalAsync(command, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return ex.Message;
        }
    }

    private static ConfigFlowStep PressStep(string description) =>
        ConfigFlowStep.InfoMessage(StepPress, "Press the button", description);

    private static LearnRequest? ReadRequest(IReadOnlyDictionary<string, object?> answers)
    {
        var name = Text(answers, FieldName);
        var kind = Text(answers, FieldKind) ?? KindInfrared;
        var frequency = Text(answers, FieldFrequency) ?? FrequencySweep;
        if (!BroadlinkCodeStore.IsValidName(name) || kind is not (KindInfrared or KindRadio)
            || (frequency != FrequencySweep && !Frequencies.Contains(frequency)))
        {
            return null;
        }

        var radio = kind == KindRadio;
        return new LearnRequest(
            name!, radio,
            radio && frequency != FrequencySweep ? double.Parse(frequency, CultureInfo.InvariantCulture) : null);
    }

    private static string? Text(IReadOnlyDictionary<string, object?> answers, string field) =>
        answers.TryGetValue(field, out var value) && value?.ToString()?.Trim() is { Length: > 0 } text ? text : null;

    private sealed record LearnRequest(string Name, bool Radio, double? Megahertz);
}

internal sealed record CodeAudit(string Name);
