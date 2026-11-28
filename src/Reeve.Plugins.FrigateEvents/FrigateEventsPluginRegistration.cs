using Reeve.PluginAbstractions;

namespace Reeve.Plugins.FrigateEvents;

public sealed class FrigateEventsPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
        [new FrigateEventsPluginFactory()];
}
