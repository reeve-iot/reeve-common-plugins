using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Inbound;

namespace Reeve.Plugins.HaMqttDiscovery;

public static partial class HaMqttStateParser
{
    private static ValveDevice ParseValve(
        DiscoveredValveDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts) =>
        new(id, sourceId, friendlyName, online, ts,
            IsOpen: p.GetToggle(d.IsOpen.StateKey) ?? false,
            Position: ReadIntOrNull(p, d.Position?.StateKey),
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p));

    private static HumidifierDevice ParseHumidifier(
        DiscoveredHumidifierDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts) =>
        new(id, sourceId, friendlyName, online, ts,
            IsOn: p.GetToggle(d.IsOn.StateKey) ?? false,
            CurrentHumidity: ReadDoubleOrNull(p, d.CurrentHumidity?.StateKey),
            TargetHumidity: ReadIntOrNull(p, d.TargetHumidity?.StateKey),
            Mode: d.Mode is { } mode ? p.GetString(mode.StateKey) : null,
            DeviceClass: d.DeviceClass?.AllowedValues.Single(),
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p));

    private static WaterHeaterDevice ParseWaterHeater(
        DiscoveredWaterHeaterDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var mode = d.Mode is { } feature ? p.GetString(feature.StateKey) : null;
        return new WaterHeaterDevice(id, sourceId, friendlyName, online, ts,
            IsOn: !string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase),
            CurrentTemperature: HaTemperature.ToCelsius(ReadDoubleOrNull(p, d.CurrentTemperature?.StateKey), d.CurrentTemperature?.Unit),
            TargetTemperature: HaTemperature.ToCelsius(ReadDoubleOrNull(p, d.TargetTemperature?.StateKey), d.TargetTemperature?.Unit),
            Mode: mode,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static VacuumDevice ParseVacuum(
        DiscoveredVacuumDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts) =>
        new(id, sourceId, friendlyName, online, ts,
            Activity: d.Activity is { } activity ? p.GetMapped(activity.StateKey, HaMqttCanonicalMaps.VacuumActivity) : null,
            FanSpeed: d.FanSpeed is { } speed ? p.GetString(speed.StateKey) : null,
            BatteryLevel: ReadDoubleOrNull(p, d.BatteryLevel?.StateKey),
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p));

    private static AlarmControlPanelDevice? ParseAlarmPanel(
        DiscoveredAlarmControlPanelDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts) =>
        p.GetString(d.State.StateKey) is { } state
            ? new AlarmControlPanelDevice(id, sourceId, friendlyName, online, ts, state, UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p))
            : null;

    private static int? ReadIntOrNull(VendorPayload p, string? key) =>
        ReadDoubleOrNull(p, key) is { } value ? (int)Math.Round(value, MidpointRounding.AwayFromZero) : null;
}
