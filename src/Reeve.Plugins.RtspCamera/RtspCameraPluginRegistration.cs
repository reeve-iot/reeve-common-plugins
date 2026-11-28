using Reeve.PluginAbstractions;

namespace Reeve.Plugins.RtspCamera;

public sealed class RtspCameraPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new RtspCameraPluginFactory()];
}
