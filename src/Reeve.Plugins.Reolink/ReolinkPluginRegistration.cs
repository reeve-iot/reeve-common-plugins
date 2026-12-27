using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Reolink;

public sealed class ReolinkPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new ReolinkPluginFactory()];
}
