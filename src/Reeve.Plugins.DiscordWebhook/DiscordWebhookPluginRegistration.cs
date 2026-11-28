using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.DiscordWebhook;

public sealed class DiscordWebhookPluginRegistration : IPluginRegistration, IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
        [new DiscordWebhookPluginFactory()];

    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() =>
        [new DiscordSendMessageBlockFactory()];
}
