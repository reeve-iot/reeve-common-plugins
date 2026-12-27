using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Meross;

public sealed class MerossPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new MerossPluginFactory()];
}
