using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ;

public sealed class LgThinQPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new LgThinQPluginFactory()];
}
