using Reeve.PluginAbstractions;

namespace Reeve.Plugins.ESPHome;

public sealed class EspHomePluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
        [new EspHomePluginFactory()];
}
