using Reeve.PluginAbstractions;

namespace Reeve.Plugins.ESPHome;

public sealed class ESPHomePluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
        [new ESPHomePluginFactory()];
}
