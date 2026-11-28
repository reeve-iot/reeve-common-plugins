using Reeve.PluginAbstractions;

namespace Reeve.Plugins.DLNA;

public sealed class DlnaPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new DlnaPluginFactory()];
}
