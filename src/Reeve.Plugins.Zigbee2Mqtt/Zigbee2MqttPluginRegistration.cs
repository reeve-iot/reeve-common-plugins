using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Zigbee2Mqtt;

public sealed class Zigbee2MqttPluginRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() =>
        [new Zigbee2MqttPluginFactory()];
}
