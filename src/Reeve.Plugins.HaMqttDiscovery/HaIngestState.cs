using System.Collections.Concurrent;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed class HaIngestState(HaChannelNumberMap channelNumbers, string discoveryPrefix)
{
    private volatile bool _stopped;

    public bool Stopped
    {
        get => _stopped;
        set => _stopped = value;
    }

    public HaDeviceRegistry Registry { get; private set; } = new(channelNumbers, discoveryPrefix);

    public ConcurrentDictionary<string, Dictionary<string, string>> DeviceStates { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void ResetRegistry() => Registry = new HaDeviceRegistry(channelNumbers, discoveryPrefix);
}
