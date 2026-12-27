namespace Reeve.Plugins.HomeConnect.Devices;

internal static class ApplianceDoors
{
    public static bool Any(ApplianceSnapshot snapshot) => Of(snapshot).Any();

    public static IEnumerable<ApplianceItem> Of(ApplianceSnapshot snapshot)
        => snapshot.Status.Values
            .Where(item => item.Key.StartsWith(ApplianceKeys.CompartmentDoorPrefix, StringComparison.Ordinal))
            .OrderBy(item => item.Key, StringComparer.Ordinal);

    public static string SourceId(ApplianceSnapshot snapshot, ApplianceItem door)
        => $"{snapshot.Info.Id}:door:{ApplianceKeys.Token(door.Key)}";

    public static string Name(ApplianceSnapshot snapshot, ApplianceItem door)
        => $"{snapshot.Info.Name} {ApplianceKeys.Words(door.Key).ToLowerInvariant()} door";

    public static bool? IsOpen(ApplianceItem door) => door.Text switch
    {
        "Refrigeration.Common.EnumType.Door.States.Open" or "BSH.Common.EnumType.DoorState.Open" => true,
        "Refrigeration.Common.EnumType.Door.States.Closed" or "BSH.Common.EnumType.DoorState.Closed" => false,
        _ => null,
    };
}
