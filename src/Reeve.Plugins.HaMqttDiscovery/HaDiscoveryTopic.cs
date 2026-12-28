namespace Reeve.Plugins.HaMqttDiscovery;

internal static class HaDiscoveryTopic
{
    public const string GivenUp = "";

    private const string DevicePrefix = "device/";

    public static string OfComponent(string componentType, string nodeId, string objectId) => $"{componentType}/{nodeId}/{objectId}";

    public static string OfDevice(string nodeId, string objectId) => $"{DevicePrefix}{nodeId}/{objectId}";

    public static bool IsOfDevice(string topic) => topic.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase);
}
