using Reeve.PluginAbstractions;

namespace Reeve.Plugins.AppleTv;

public sealed class AppleTvPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new AppleTvPluginFactory()];
}
