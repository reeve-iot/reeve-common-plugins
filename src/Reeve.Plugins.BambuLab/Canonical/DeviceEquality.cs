using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.BambuLab.Canonical;

internal static class DeviceEquality
{
    public static bool Same(CanonicalDevice left, CanonicalDevice right) => (left, right) switch
    {
        (ApplianceDevice a, ApplianceDevice b) =>
            a with { UnmappedProperties = null, Channels = null } == b with { UnmappedProperties = null, Channels = null }
            && SameItems(a.UnmappedProperties, b.UnmappedProperties)
            && SameItems(a.Channels, b.Channels),
        (SensorDevice a, SensorDevice b) =>
            a with { UnmappedProperties = null } == b with { UnmappedProperties = null }
            && SameItems(a.UnmappedProperties, b.UnmappedProperties),
        _ => left.Equals(right),
    };

    public static bool Same(TypedDiscoveredDevice left, TypedDiscoveredDevice right) => (left, right) switch
    {
        (DiscoveredApplianceDevice a, DiscoveredApplianceDevice b) =>
            a with { UnmappedProperties = null, Channels = null } == b with { UnmappedProperties = null, Channels = null }
            && SameItems(a.UnmappedProperties, b.UnmappedProperties)
            && SameChannels(a.Channels, b.Channels),
        (DiscoveredSensorDevice a, DiscoveredSensorDevice b) =>
            a with { UnmappedProperties = null } == b with { UnmappedProperties = null }
            && SameItems(a.UnmappedProperties, b.UnmappedProperties),
        _ => left.Equals(right),
    };

    private static bool SameChannels(
        IReadOnlyList<DiscoveredApplianceChannel>? left, IReadOnlyList<DiscoveredApplianceChannel>? right) =>
        SameItems(left?.Select(WithoutMembers), right?.Select(WithoutMembers))
        && SameItems(left?.SelectMany(c => c.Members ?? []), right?.SelectMany(c => c.Members ?? []));

    private static DiscoveredApplianceChannel WithoutMembers(DiscoveredApplianceChannel channel) => channel with { Members = null };

    private static bool SameItems<T>(IEnumerable<T>? left, IEnumerable<T>? right) =>
        left is null || right is null ? left is null && right is null : left.SequenceEqual(right);
}
