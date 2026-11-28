using Reeve.PluginAbstractions;

namespace Reeve.Plugins.MideaAc;

public sealed class MideaAcPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new MideaAcPluginFactory()];
}
