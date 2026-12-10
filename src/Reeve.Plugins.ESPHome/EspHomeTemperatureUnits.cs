using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.ESPHome;

internal static class EspHomeTemperatureUnits
{
    private const double KelvinAtZeroCelsius = 273.15d;

    public static double? SensorReadingToCelsius(double? value, string? unitOfMeasurement) =>
        value is not { } reading ? null : unitOfMeasurement?.Trim() switch
        {
            "°F" or "F" or "℉" => UnitConverters.FahrenheitToCelsius(reading),
            "K" => reading - KelvinAtZeroCelsius,
            _ => reading,
        };

    public static double ToCelsius(double value, TemperatureUnit unit) => unit switch
    {
        TemperatureUnit.Fahrenheit => UnitConverters.FahrenheitToCelsius(value),
        TemperatureUnit.Kelvin => value - KelvinAtZeroCelsius,
        _ => value,
    };

    public static double FromCelsius(double celsius, TemperatureUnit unit) => unit switch
    {
        TemperatureUnit.Fahrenheit => UnitConverters.CelsiusToFahrenheit(celsius),
        TemperatureUnit.Kelvin => celsius + KelvinAtZeroCelsius,
        _ => celsius,
    };

    public static double StepToCelsius(double step, TemperatureUnit unit) =>
        unit == TemperatureUnit.Fahrenheit ? step * 5d / 9d : step;
}
