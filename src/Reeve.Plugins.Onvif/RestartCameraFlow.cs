using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif;

internal sealed class RestartCameraFlow(Func<CancellationToken, Task> restart) : IInstanceActionFlow
{
    internal const string StepConfirm = "restart-confirm";

    public string ActionId => "restart-camera";

    public string Label => "Restart the camera";

    public ConfigFlowStep StartStep => ConfigFlowStep.InfoMessage(
        StepConfirm, "Restart the camera",
        "The camera restarts when you continue. It is offline in Reeve, and records nothing, until it is back.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
    {
        if (stepId != StepConfirm)
        {
            return new ConfigFlowResult.Error($"Unknown action flow step '{stepId}'.");
        }

        try
        {
            await restart(cancellationToken).ConfigureAwait(false);
        }
        catch (OnvifUnansweredException ex) when (ex.MayHaveRun)
        {
            return new ConfigFlowResult.Error($"The camera did not confirm: {ex.Message}. It may be restarting.");
        }
        catch (Exception ex) when (ex is OnvifException or InvalidOperationException)
        {
            return new ConfigFlowResult.Error($"The camera was not restarted: {ex.Message}");
        }

        return new ConfigFlowResult.Finish(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["Description"] = "The camera is restarting.",
        });
    }
}
