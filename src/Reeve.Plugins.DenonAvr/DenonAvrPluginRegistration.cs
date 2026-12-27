using Reeve.PluginAbstractions;

namespace Reeve.Plugins.DenonAvr;

public sealed class DenonAvrPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new DenonAvrPluginFactory()];
}
