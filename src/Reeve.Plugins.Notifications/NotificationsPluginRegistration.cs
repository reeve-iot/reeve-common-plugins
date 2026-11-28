using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Notifications;

public sealed class NotificationsPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
    [
        new NotificationsPluginFactory()
    ];
}
