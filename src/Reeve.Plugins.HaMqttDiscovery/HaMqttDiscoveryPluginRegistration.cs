using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery;

public sealed class HaMqttDiscoveryPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
        [new HaMqttDiscoveryPluginFactory()];
}
