using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Cast;

public sealed class CastPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new CastPluginFactory()];
}
