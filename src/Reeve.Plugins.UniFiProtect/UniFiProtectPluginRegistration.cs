using Reeve.PluginAbstractions;

namespace Reeve.Plugins.UniFiProtect;

public sealed class UniFiProtectPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new UniFiProtectPluginFactory()];
}
