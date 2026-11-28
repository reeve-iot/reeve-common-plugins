using Reeve.PluginAbstractions;

namespace Reeve.Plugins.UniFi;

public sealed class UniFiPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new UniFiPluginFactory()];
}
