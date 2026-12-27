using Reeve.PluginAbstractions;

namespace Reeve.Plugins.SamsungTv;

public sealed class SamsungTvPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new SamsungTvPluginFactory()];
}
