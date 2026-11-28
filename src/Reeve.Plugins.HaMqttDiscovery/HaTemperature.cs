using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.HaMqttDiscovery;

internal static class HaTemperature
{
    public static bool IsFahrenheit(string? unit) =>
        unit is not null && (unit.Equals("F", StringComparison.OrdinalIgnoreCase) || unit.Equals("°F", StringComparison.OrdinalIgnoreCase));

    public static double? ToCelsius(double? value, string? unit) =>
        value is { } reading && IsFahrenheit(unit) ? UnitConverters.FahrenheitToCelsius(reading) : value;

    public static double? RangeToCelsius(double? value, bool fahrenheit) =>
        value is { } bound && fahrenheit ? Math.Round(UnitConverters.FahrenheitToCelsius(bound), 1) : value;
}
