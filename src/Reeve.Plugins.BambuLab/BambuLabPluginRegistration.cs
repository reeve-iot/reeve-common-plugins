using Reeve.PluginAbstractions;

namespace Reeve.Plugins.BambuLab;

public sealed class BambuLabPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new BambuLabPluginFactory()];
}
