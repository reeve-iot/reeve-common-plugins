using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Devices;

internal sealed record TemperatureZone(int Channel, string SettingKey, string Label);

internal static class ApplianceTemperatures
{
    public const int CavityChannel = 10;
    public const string TargetMember = "targetTemperature";
    public const string CurrentMember = "currentTemperature";

    public static IReadOnlyList<TemperatureZone> Zones { get; } =
    [
        new(1, "Refrigeration.FridgeFreezer.Setting.SetpointTemperatureRefrigerator", "Refrigerator"),
        new(2, "Refrigeration.FridgeFreezer.Setting.SetpointTemperatureFreezer", "Freezer"),
        new(3, "Refrigeration.Common.Setting.BottleCooler.SetpointTemperature", "Bottle cooler"),
        new(4, "Refrigeration.Common.Setting.ChillerLeft.SetpointTemperature", "Left chiller"),
        new(5, "Refrigeration.Common.Setting.ChillerCommon.SetpointTemperature", "Chiller"),
        new(6, "Refrigeration.Common.Setting.ChillerRight.SetpointTemperature", "Right chiller"),
        new(7, "Refrigeration.Common.Setting.WineCompartment.SetpointTemperature", "Wine compartment"),
        new(8, "Refrigeration.Common.Setting.WineCompartment2.SetpointTemperature", "Wine compartment 2"),
        new(9, "Refrigeration.Common.Setting.WineCompartment3.SetpointTemperature", "Wine compartment 3"),
    ];

    public static bool IsSetpoint(string key) => Zones.Any(zone => zone.SettingKey == key);

    public static string StateKey(int channel, string member) => $"appliance.channels[{channel}].{member}";

    public static double? ToCelsius(double? value, string? unit)
        => value is not { } degrees
            ? null
            : unit switch
            {
                "°C" => degrees,
                "°F" => Math.Round((degrees - 32) * 5 / 9, 1),
                _ => null,
            };

    public static double FromCelsius(double celsius, string? unit)
        => unit == "°F" ? Math.Round((celsius * 9 / 5) + 32) : celsius;

    public static DiscoveredChannelMember Target(int channel, ApplianceItem item)
    {
        var writable = item.Limits?.Writable is true;
        return new DiscoveredChannelMember(
            TargetMember, StateKey(channel, TargetMember), "Target temperature", writable,
            writable ? ToCelsius(item.Limits!.Min, item.Unit) : null,
            writable ? ToCelsius(item.Limits!.Max, item.Unit) : null,
            writable && item.Unit == "°C" ? item.Limits!.Step : null);
    }
}
