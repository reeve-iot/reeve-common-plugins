using Reeve.PluginAbstractions;

namespace Reeve.Plugins.AndroidTvRemote;

public sealed class AndroidTvRemotePluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new AndroidTvRemotePluginFactory()];
}
