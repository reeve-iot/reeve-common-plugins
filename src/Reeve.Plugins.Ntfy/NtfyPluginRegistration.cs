using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.Ntfy;

public sealed class NtfyPluginRegistration : IPluginRegistration, IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new NtfyPluginFactory()];

    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => [new NtfyPublishBlockFactory()];
}
