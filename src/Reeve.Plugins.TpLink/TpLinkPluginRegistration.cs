using Reeve.PluginAbstractions;

namespace Reeve.Plugins.TpLink;

public sealed class TpLinkPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new TpLinkPluginFactory()];
}
