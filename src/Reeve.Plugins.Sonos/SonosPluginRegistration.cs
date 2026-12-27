using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Sonos;

public sealed class SonosPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new SonosPluginFactory()];
}
