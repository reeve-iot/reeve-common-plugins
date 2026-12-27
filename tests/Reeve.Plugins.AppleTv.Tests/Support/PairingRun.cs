using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.AppleTv.Support;

internal sealed class PairingRun(AppleTvPluginFactory factory, IPluginHostServices host, Dictionary<string, object?> device)
{
    private readonly string flowId = Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, IReadOnlyDictionary<string, object?>> prior = [];

    public Task<ConfigFlowResult> StartAsync() => SubmitAsync(AppleTvPluginFactory.DeviceStepId, device);

    public Task<ConfigFlowResult> EnterAsync(string stepId, string pin) =>
        SubmitAsync(stepId, new Dictionary<string, object?> { [AppleTvPluginFactory.PinField] = pin });

    public ValueTask AbandonAsync() => factory.OnFlowEndedAsync(flowId, default, CancellationToken.None);

    private async Task<ConfigFlowResult> SubmitAsync(string stepId, Dictionary<string, object?> answers)
    {
        var result = await factory.SubmitAsync(stepId, answers, new ConfigFlowContext
        {
            FlowId = flowId,
            UserId = Guid.NewGuid(),
            PluginTypeId = factory.PluginTypeId,
            HostServices = host,
            PriorStepAnswers = prior,
        }, CancellationToken.None);
        prior[stepId] = answers;
        return result;
    }

    public static Dictionary<string, string> ConfigOf(ConfigFlowResult result) =>
        ((ConfigFlowResult.Finish)result).FinalConfig.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "");
}
