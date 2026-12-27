using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.Onvif;

internal sealed class ReplaceCameraFlow(CameraMemory memory) : IInstanceActionFlow
{
    internal const string StepConfirm = "replace-confirm";

    public string ActionId => "replace-camera";

    public string Label => "Use the camera at this address now";

    public ConfigFlowStep StartStep => ConfigFlowStep.InfoMessage(
        StepConfirm, "Use the camera at this address now",
        "The camera that answers at the address of this instance takes over its devices in Reeve, with their history and automations.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
    {
        if (stepId != StepConfirm)
        {
            return new ConfigFlowResult.Error($"Unknown action flow step '{stepId}'.");
        }

        if (!memory.Lasts)
        {
            return new ConfigFlowResult.Error("Save the configuration of this instance again to use the new camera.");
        }

        if (!await memory.ForgetIdentityAsync(cancellationToken).ConfigureAwait(false))
        {
            return new ConfigFlowResult.Error("Reeve's storage did not take the change, so nothing is different. Try again later.");
        }

        return new ConfigFlowResult.Finish(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["Description"] = "The new camera is used from its next answer on.",
        });
    }
}
