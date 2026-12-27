using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeKitController;

public sealed class HomeKitControllerPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new HomeKitControllerPluginFactory()];
}
