using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Broadlink;

public sealed class BroadlinkPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new BroadlinkPluginFactory()];
}
