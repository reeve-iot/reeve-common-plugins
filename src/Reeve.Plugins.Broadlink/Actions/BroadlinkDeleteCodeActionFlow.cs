using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Plugins.Broadlink.Codes;

namespace Reeve.Plugins.Broadlink.Actions;

internal sealed class BroadlinkDeleteCodeActionFlow(BroadlinkPlugin plugin) : IInstanceActionFlow
{
    internal const string StepForm = "delete-form";
    internal const string FieldName = "Name";

    public string ActionId => "delete-code";

    public string Label => "Delete a learned code";

    public ConfigFlowStep StartStep => ConfigFlowStep.Form(
        StepForm,
        "Delete a learned code",
        [
            new PluginConfigField(FieldName, "Code name", PluginConfigFieldType.Text,
                Required: true, Sensitive: false, DefaultValue: null,
                Description: Describe()),
        ],
        description: "The code is removed from this remote in Reeve. A workflow that still sends it will fail.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context,
        CancellationToken cancellationToken)
    {
        if (stepId != StepForm)
        {
            return new ConfigFlowResult.Error($"Unknown action flow step '{stepId}'.");
        }

        var name = answers.TryGetValue(FieldName, out var value) ? value?.ToString()?.Trim() : null;
        if (!BroadlinkCodeStore.IsValidName(name))
        {
            return new ConfigFlowResult.Retry("Enter the name of a learned code.");
        }

        try
        {
            await plugin.RunInternalAsync(BroadlinkRawCommand.DeleteCode(name!), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new ConfigFlowResult.Retry(ex.Message);
        }

        await context.HostServices.AuditSink.WriteAsync(
            "BroadlinkCodeDeleted", "PluginInstance", actorUserId: context.UserId, metadata: new CodeAudit(name!),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ConfigFlowResult.Finish(new Dictionary<string, object?>
        {
            ["Success"] = true,
            ["Description"] = $"The code '{name}' is deleted.",
        });
    }

    private string Describe()
    {
        if (plugin.IsFollower)
        {
            return "The names are listed as the allowed values of 'Send learned code' on the device's page.";
        }

        var names = plugin.GetCodeNames();
        return names.Count == 0
            ? "This remote has no learned code."
            : "Learned codes: " + string.Join(", ", names) + ".";
    }
}
