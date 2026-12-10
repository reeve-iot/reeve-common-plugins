using Google.Protobuf;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Plugins.ESPHome;

internal static class EspHomeStateValues
{
    public const string CoverOperationKey = "operation";
    public const string CoverTiltKey = "tilt";
    public const string FanSpeedPercentKey = "speed_percent";

    public static Dictionary<string, object?>? From(IMessage entity, IMessage state) => state switch
    {
        BinarySensorStateResponse m => new() { ["state"] = m.State },
        FanStateResponse m => Fan(entity as ListEntitiesFanResponse, m),
        LightStateResponse m => Light(entity as ListEntitiesLightResponse, m),
        SensorStateResponse m => new() { [EspHomeDiscoveryMapper.GetSensorStateKey((entity as ListEntitiesSensorResponse)?.DeviceClass)] = m.MissingState ? null : Reading(m.State) },
        SwitchStateResponse m => new() { ["state"] = m.State },
        TextSensorStateResponse m => new() { ["state"] = m.State },
        CoverStateResponse m => Cover(entity as ListEntitiesCoverResponse, m),
        ClimateStateResponse m => Climate(entity as ListEntitiesClimateResponse, m),
        LockStateResponse m => new() { ["state"] = m.State.ToString() },
        _ => null,
    };

    private static Dictionary<string, object?> Climate(ListEntitiesClimateResponse? entity, ClimateStateResponse m)
    {
        var unit = entity?.TemperatureUnit ?? TemperatureUnit.Celsius;
        double? Celsius(float value) => Reading(value) is { } reading ? EspHomeTemperatureUnits.ToCelsius(reading, unit) : null;

        var values = new Dictionary<string, object?>();
        if (entity is null || EspHomeDiscoveryMapper.SupportsCurrentTemperature(entity))
        {
            values["current_temperature"] = Celsius(m.CurrentTemperature);
        }
        if (entity is not null && EspHomeDiscoveryMapper.UsesTwoPointTarget(entity))
        {
            values["target_temperature_low"] = Celsius(m.TargetTemperatureLow);
            values["target_temperature_high"] = Celsius(m.TargetTemperatureHigh);
        }
        else
        {
            values["target_temperature"] = Celsius(m.TargetTemperature);
        }
        values["mode"] = m.Mode.ToString();
        return values;
    }

    private static Dictionary<string, object?> Light(ListEntitiesLightResponse? entity, LightStateResponse m)
    {
        var values = new Dictionary<string, object?>
        {
            ["state"] = m.State,
            ["brightness"] = Reading(m.Brightness) is { } brightness ? Math.Round(brightness * 100.0, 1) : null,
        };
        if (float.IsFinite(m.ColorTemperature) && m.ColorTemperature > 0)
            values["color_temperature"] = m.ColorTemperature;
        if (entity?.SupportedColorModes.Any(EspHomeDiscoveryMapper.IsRgbColorMode) == true)
        {
            var complete = float.IsFinite(m.Red) && float.IsFinite(m.Green) && float.IsFinite(m.Blue);
            values["red"] = complete ? Channel(m.Red) : null;
            values["green"] = complete ? Channel(m.Green) : null;
            values["blue"] = complete ? Channel(m.Blue) : null;
        }
        if (!string.IsNullOrEmpty(m.Effect))
            values["effect"] = m.Effect;
        return values;
    }

    private static Dictionary<string, object?> Fan(ListEntitiesFanResponse? entity, FanStateResponse m)
    {
        var values = new Dictionary<string, object?>
        {
            ["state"] = m.State,
        };
        if (entity is not null && EspHomeDiscoveryMapper.HasSpeedLevels(entity))
            values[FanSpeedPercentKey] = (int)Math.Round(Math.Clamp(m.SpeedLevel, 0, entity.SupportedSpeedCount) * 100.0 / entity.SupportedSpeedCount);
        if (!string.IsNullOrEmpty(m.PresetMode))
            values["preset_mode"] = m.PresetMode;
        return values;
    }

    private static Dictionary<string, object?> Cover(ListEntitiesCoverResponse? entity, CoverStateResponse m)
    {
        var values = new Dictionary<string, object?>
        {
            ["position"] = Reading(m.Position) is { } position ? Math.Round(position * 100.0) : null,
            [CoverOperationKey] = m.CurrentOperation switch
            {
                CoverOperation.IsOpening => CoverStateTokens.Opening,
                CoverOperation.IsClosing => CoverStateTokens.Closing,
                _ => null,
            },
        };
        if (entity?.SupportsTilt == true)
            values[CoverTiltKey] = Reading(m.Tilt) is { } tilt ? Math.Round(tilt * 100.0) : null;
        return values;
    }

    private static float? Reading(float value) => float.IsFinite(value) ? value : null;

    private static int Channel(float value) => (int)Math.Round(Math.Clamp(value, 0f, 1f) * 255.0);
}
