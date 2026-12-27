using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect;

public sealed class HomeConnectPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new HomeConnectPluginFactory()];
}
