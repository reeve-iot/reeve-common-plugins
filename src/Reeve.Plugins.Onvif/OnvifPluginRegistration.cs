using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Onvif;

public sealed class OnvifPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new OnvifPluginFactory()];
}
