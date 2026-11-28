using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Nut;

public sealed class NutPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new NutPluginFactory()];
}
