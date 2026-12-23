using System.Globalization;
using Reeve.PluginAuthoring.Commands;

namespace Reeve.Plugins.HaMqttDiscovery;

public static partial class HaMqttCommandTranslator
{
    private const string ValveIsOpenKey = "valve.isOpen";
    private const string ValvePositionKey = "valve.position";

    private const string HumidifierIsOnKey = "humidifier.isOn";
    private const string HumidifierTargetHumidityKey = "humidifier.targetHumidity";
    private const string HumidifierModeKey = "humidifier.mode";

    private const string WaterHeaterIsOnKey = "waterheater.isOn";
    private const string WaterHeaterTargetTemperatureKey = "waterheater.targetTemperature";
    private const string WaterHeaterModeKey = "waterheater.mode";

    private const string VacuumCommandKey = "vacuum.command";
    private const string VacuumFanSpeedKey = "vacuum.fanSpeed";

    private static void TranslateValve(
        DeviceCommandReader reader, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result)
    {
        SendToggle(reader, routes, result, ValveIsOpenKey, "is_open");
        if (routes.TryGetValue(PositionCommandKey, out var route) && route.Scale is { } scale && reader.GetNumber(ValvePositionKey) is { } position)
            result.Add(ValvePositionKey, route, scale.FromPercent(position).ToString(CultureInfo.InvariantCulture));
    }

    private static void TranslateHumidifier(
        DeviceCommandReader reader, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result)
    {
        SendToggle(reader, routes, result, HumidifierIsOnKey, StateCommandKey);
        if (routes.TryGetValue("target_humidity", out var route) && reader.GetNumber(HumidifierTargetHumidityKey) is { } humidity)
            result.Add(HumidifierTargetHumidityKey, route, humidity.ToString(CultureInfo.InvariantCulture));
        SendOption(reader, routes, result, HumidifierModeKey, "mode");
    }

    private static void TranslateWaterHeater(
        DeviceCommandReader reader, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result)
    {
        SendToggle(reader, routes, result, WaterHeaterIsOnKey, "power");
        if (routes.TryGetValue(TemperatureCommandKey, out var route) && reader.GetNumber(WaterHeaterTargetTemperatureKey) is { } target)
            result.Add(WaterHeaterTargetTemperatureKey, route, Setpoint(route, target));
        SendOption(reader, routes, result, WaterHeaterModeKey, "mode");
    }

    private static void TranslateVacuum(
        DeviceCommandReader reader, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result)
    {
        if (routes.TryGetValue("command", out var route) && VendorPayloadOf(route, reader.GetToken(VacuumCommandKey)) is { } payload)
            result.Add(VacuumCommandKey, route, payload);
        SendOption(reader, routes, result, VacuumFanSpeedKey, "fan_speed");
    }

    private static void SendToggle(
        DeviceCommandReader reader, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result, string key, string commandKey)
    {
        if (routes.TryGetValue(commandKey, out var route) && reader.GetToggle(key) is { } on)
            result.Add(key, route, on ? route.PayloadOnOrDefault : route.PayloadOffOrDefault);
    }

    private static void SendOption(
        DeviceCommandReader reader, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result, string key, string commandKey)
    {
        if (routes.TryGetValue(commandKey, out var route) && reader.GetOpenEnumText(key) is { } option)
            result.Add(key, route, option);
    }
}
