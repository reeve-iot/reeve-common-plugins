using System.Collections.Frozen;
using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect.Devices;

internal static class ApplianceProperties
{
    private const string ModelKey = "model";
    private const string AlarmsKey = "alarms";
    private const string AlarmsName = "Alarms";

    private static readonly FrozenSet<string> ShownElsewhere = FrozenSet.Create(StringComparer.Ordinal,
        ApplianceKeys.PowerState, ApplianceKeys.RemainingTime, ApplianceKeys.CavityTemperature, ApplianceKeys.OvenSetpoint,
        ApplianceKeys.AirSetpoint);

    public static PropertyShape? ShapeOf(ApplianceItem item)
    {
        if (ShownElsewhere.Contains(item.Key) || item.Key.Contains(ApplianceKeys.AutoCounting, StringComparison.Ordinal)
            || item.Key.StartsWith(ApplianceKeys.CompartmentDoorPrefix, StringComparison.Ordinal)
            || ApplianceTemperatures.IsSetpoint(item.Key) || ApplianceLights.IsLightSetting(item.Key))
        {
            return null;
        }

        PropertyKind? kind = item.Value?.ValueKind switch
        {
            JsonValueKind.True or JsonValueKind.False => PropertyKind.Flag,
            JsonValueKind.Number => PropertyKind.Number,
            JsonValueKind.String => IsVendorToken(item.Text!) ? PropertyKind.Token : PropertyKind.Text,
            _ => null,
        };
        return kind is { } known ? new PropertyShape(known, item.Name ?? ApplianceKeys.Words(item.Key), item.Unit) : null;
    }

    public static IReadOnlyCollection<DiscoveredUnmappedProperty> Declare(ApplianceSnapshot snapshot)
        => Shown(snapshot)
            .Select(property => new DiscoveredUnmappedProperty(property.Key, property.Value.Name, IsControllable: false,
                property.Value.Kind switch
                {
                    PropertyKind.Flag => "boolean",
                    PropertyKind.Number => "number",
                    _ => "string",
                },
                Unit: property.Value.Unit))
            .Concat(ApplianceCommands.RawProperties(snapshot).Select(raw => new DiscoveredUnmappedProperty(
                raw.Key, raw.DisplayName!, IsControllable: raw.Writable, "string", Description: raw.Description)))
            .Append(new DiscoveredUnmappedProperty(AlarmsKey, AlarmsName, IsControllable: false, "string"))
            .Append(new DiscoveredUnmappedProperty(ModelKey, "Model", IsControllable: false, "string"))
            .ToArray();

    public static IReadOnlyList<CanonicalUnmappedProperty> Read(ApplianceSnapshot snapshot)
        => Shown(snapshot)
            .Select(property => new CanonicalUnmappedProperty(property.Key,
                property.Value.Kind switch
                {
                    PropertyKind.Flag => UnmappedPropertyValueType.Boolean,
                    PropertyKind.Number => UnmappedPropertyValueType.Number,
                    _ => UnmappedPropertyValueType.String,
                },
                ValueOf(snapshot, property.Key), property.Value.Name, Unit: property.Value.Unit))
            .Concat(ApplianceCommands.RawProperties(snapshot))
            .Append(new CanonicalUnmappedProperty(AlarmsKey, UnmappedPropertyValueType.String, Alarms(snapshot), AlarmsName))
            .Append(new CanonicalUnmappedProperty(
                ModelKey, UnmappedPropertyValueType.String, $"{snapshot.Info.Brand} {snapshot.Info.Number}".Trim(), "Model"))
            .ToArray();

    private static string Alarms(ApplianceSnapshot snapshot)
    {
        var events = snapshot.Events.Values.Where(item => ApplianceKeys.IsEvent(item.Key)).ToList();
        if (events.Count == 0)
        {
            return "unknown";
        }

        var present = events.Where(item => item.Text == ApplianceProjection.Present).ToList();
        if (present.Count == 0)
        {
            return events.Exists(item => item.InDoubtSince is not null) ? "unknown" : "none";
        }

        return present.TrueForAll(item => item.InDoubtSince is not null) ? "unconfirmed" : "present";
    }

    private static IEnumerable<KeyValuePair<string, PropertyShape>> Shown(ApplianceSnapshot snapshot)
        => snapshot.Properties.Where(property => !ApplianceKeys.IsPhase(property.Key)
            && (property.Key != ApplianceKeys.DoorState || !ApplianceDoors.Any(snapshot)));

    private static string? ValueOf(ApplianceSnapshot snapshot, string key)
    {
        if (ApplianceKeys.ProgressKeys.Contains(key) && !snapshot.ProgramIsUnderWay)
        {
            return null;
        }

        var item = snapshot.Status.GetValueOrDefault(key) ?? snapshot.Settings.GetValueOrDefault(key)
            ?? snapshot.Events.GetValueOrDefault(key);
        return item?.Text is { } text && IsVendorToken(text)
            ? ApplianceKeys.ProgramToken(text) ?? ApplianceKeys.Token(text)
            : item?.Value.Plain();
    }

    private static bool IsVendorToken(string text)
        => ApplianceKeys.IsKey(text)
           && (text.Contains(".EnumType.", StringComparison.Ordinal) || text.Contains(".Program.", StringComparison.Ordinal));
}
