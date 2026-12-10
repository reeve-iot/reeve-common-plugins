using Google.Protobuf;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;
using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.ESPHome;

public static class EspHomeCommandTranslator
{

    private const string LightIsOnKey = "light.isOn";
    private const string LightBrightnessKey = "light.brightness";
    private const string LightColorTemperatureKey = "light.colorTemperature";
    private const string LightColorKey = "light.color";
    private const string LightEffectKey = "light.effect";

    private const string ClimateModeKey = "climate.mode";
    private const string ClimateTargetTemperatureKey = "climate.targetTemperature";
    private const string ClimateHeatingSetpointKey = "climate.heatingSetpoint";
    private const string ClimateCoolingSetpointKey = "climate.coolingSetpoint";

    private const string LockStateKey = "lock.lockState";

    private const string CoverStateKey = "cover.state";
    private const string CoverPositionKey = "cover.position";
    private const string CoverTiltPercentKey = "cover.tiltPercent";

    private const string FanIsOnKey = "fan.isOn";
    private const string FanPresetModeKey = "fan.presetMode";
    private const string FanPercentKey = "fan.percent";

    private const double NativeBrightnessMax = 1.0d;

    private const double CanonicalColorChannelMax = 255.0d;

    public static IMessage? Translate(DeviceCommand command, IMessage entity)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(entity);

        var reader = new DeviceCommandReader(command);

        return entity switch
        {
            ListEntitiesLightResponse light => TranslateLight(reader, light),
            ListEntitiesLockResponse lockEntity => TranslateLock(reader, lockEntity),
            ListEntitiesClimateResponse climate => TranslateClimate(reader, climate),
            ListEntitiesCoverResponse cover => TranslateCover(reader, cover),
            ListEntitiesFanResponse fan => TranslateFan(reader, fan),

            _ => null,
        };
    }

    private static LightCommandRequest TranslateLight(DeviceCommandReader reader, ListEntitiesLightResponse entity)
    {
        var request = new LightCommandRequest { Key = entity.Key };

        if (reader.GetToggle(LightIsOnKey) is { } isOn)
        {
            request.HasState = true;
            request.State = isOn;
        }

        if (reader.GetNumber(LightBrightnessKey) is { } percent)
        {
            request.HasBrightness = true;
            request.Brightness = (float)(UnitConverters.Clamp(percent, 0d, 100d) / 100d * NativeBrightnessMax);
        }

        if (reader.GetNumberWire(LightColorTemperatureKey, UnitConverters.KelvinToMireds) is { } mireds)
        {
            request.HasColorTemperature = true;
            request.ColorTemperature = mireds;
        }

        if (reader.GetColor(LightColorKey) is { } color)
        {
            request.HasRgb = true;
            request.Red = (float)(color.Red / CanonicalColorChannelMax);
            request.Green = (float)(color.Green / CanonicalColorChannelMax);
            request.Blue = (float)(color.Blue / CanonicalColorChannelMax);
        }

        if (reader.GetText(LightEffectKey) is { } effect)
        {
            request.HasEffect = true;
            request.Effect = effect;
        }

        return request;
    }

    private static CoverCommandRequest TranslateCover(DeviceCommandReader reader, ListEntitiesCoverResponse entity)
    {
        var request = new CoverCommandRequest { Key = entity.Key };

        switch (reader.GetTokenWire(CoverStateKey, CoverCommandWireMap))
        {
            case CoverStateTokens.Open:
                request.HasPosition = true;
                request.Position = 1f;
                break;
            case CoverStateTokens.Close:
                request.HasPosition = true;
                request.Position = 0f;
                break;
            case CoverStateTokens.Stop:
                if (!entity.SupportsStop)
                    throw new InvalidOperationException($"ESPHome cover '{entity.ObjectId}' does not support stop.");
                request.Stop = true;
                break;
        }

        if (reader.GetNumber(CoverPositionKey) is { } percent)
        {
            if (!entity.SupportsPosition)
                throw new InvalidOperationException($"ESPHome cover '{entity.ObjectId}' does not support a position.");
            request.HasPosition = true;
            request.Position = (float)(UnitConverters.Clamp(percent, 0d, 100d) / 100d);
        }

        if (reader.GetNumber(CoverTiltPercentKey) is { } tilt)
        {
            if (!entity.SupportsTilt)
                throw new InvalidOperationException($"ESPHome cover '{entity.ObjectId}' does not support tilt.");
            request.HasTilt = true;
            request.Tilt = (float)(UnitConverters.Clamp(tilt, 0d, 100d) / 100d);
        }

        return request;
    }

    private static FanCommandRequest TranslateFan(DeviceCommandReader reader, ListEntitiesFanResponse entity)
    {
        var request = new FanCommandRequest { Key = entity.Key };

        if (reader.GetToggle(FanIsOnKey) is { } isOn)
        {
            request.HasState = true;
            request.State = isOn;
        }

        if (reader.GetNumber(FanPercentKey) is { } percent)
        {
            if (!EspHomeDiscoveryMapper.HasSpeedLevels(entity))
                throw new InvalidOperationException($"ESPHome fan '{entity.ObjectId}' has no speed levels.");
            var level = SpeedLevel(percent, entity.SupportedSpeedCount);
            if (level == 0)
            {
                request.HasState = true;
                request.State = false;
            }
            else
            {
                request.HasSpeedLevel = true;
                request.SpeedLevel = level;
                if (!request.HasState)
                {
                    request.HasState = true;
                    request.State = true;
                }
            }
        }

        if (reader.GetText(FanPresetModeKey) is { } preset)
        {
            if (!entity.SupportedPresetModes.Contains(preset))
                throw new InvalidOperationException($"ESPHome fan '{entity.ObjectId}' does not list preset '{preset}'.");
            request.HasPresetMode = true;
            request.PresetMode = preset;
        }

        return request;
    }

    private static int SpeedLevel(double percent, int speedCount)
    {
        var clamped = UnitConverters.Clamp(percent, 0d, 100d);
        return clamped <= 0d ? 0 : Math.Clamp((int)Math.Round(clamped * speedCount / 100d), 1, speedCount);
    }

    private static LockCommandRequest TranslateLock(DeviceCommandReader reader, ListEntitiesLockResponse entity)
    {
        var wire = reader.GetTokenWire(LockStateKey, LockCommandWireMap)
            ?? throw new InvalidOperationException($"The command for ESPHome lock '{entity.ObjectId}' carries no lock state.");

        return new LockCommandRequest { Key = entity.Key, Command = Enum.Parse<LockCommand>(wire) };
    }

    private static ClimateCommandRequest TranslateClimate(DeviceCommandReader reader, ListEntitiesClimateResponse entity)
    {
        var request = new ClimateCommandRequest { Key = entity.Key };

        if (reader.GetTokenWire(ClimateModeKey, ClimateModeWireMap) is { } wire)
        {
            var mode = Enum.Parse<ClimateMode>(wire);
            if (!entity.SupportedModes.Contains(mode))
                throw new InvalidOperationException($"ESPHome climate '{entity.ObjectId}' does not support mode '{wire}'.");
            request.HasMode = true;
            request.Mode = mode;
        }

        if (reader.GetNumber(ClimateTargetTemperatureKey) is { } target)
        {
            request.HasTargetTemperature = true;
            request.TargetTemperature = (float)EspHomeTemperatureUnits.FromCelsius(target, entity.TemperatureUnit);
        }

        if (reader.GetNumber(ClimateHeatingSetpointKey) is { } heating)
        {
            request.HasTargetTemperatureLow = true;
            request.TargetTemperatureLow = (float)EspHomeTemperatureUnits.FromCelsius(heating, entity.TemperatureUnit);
        }
        if (reader.GetNumber(ClimateCoolingSetpointKey) is { } cooling)
        {
            request.HasTargetTemperatureHigh = true;
            request.TargetTemperatureHigh = (float)EspHomeTemperatureUnits.FromCelsius(cooling, entity.TemperatureUnit);
        }

        return request;
    }

    private static readonly WireMap<string> CoverCommandWireMap = WireMap.Tokens(CoverStateTokens.All)
        .Map(CoverStateTokens.Open, CoverStateTokens.Open)
        .Map(CoverStateTokens.Close, CoverStateTokens.Close)
        .Map(CoverStateTokens.Stop, CoverStateTokens.Stop)
        .Build();

    private static readonly WireMap<string> LockCommandWireMap = WireMap.Tokens(LockStateTokens.All)
        .Map(LockStateTokens.Locked, nameof(LockCommand.LockLock))
        .Map(LockStateTokens.Unlocked, nameof(LockCommand.LockUnlock))
        .Build();

    private static readonly WireMap<string> ClimateModeWireMap = WireMap.Tokens(ClimateModeTokens.All)
        .Map(ClimateModeTokens.SystemOff, nameof(ClimateMode.Off))
        .Map(ClimateModeTokens.Heat, nameof(ClimateMode.Heat))
        .Map(ClimateModeTokens.Cool, nameof(ClimateMode.Cool))
        .Map(ClimateModeTokens.Auto, nameof(ClimateMode.Auto))
        .Map(ClimateModeTokens.Dry, nameof(ClimateMode.Dry))
        .Map(ClimateModeTokens.FanOnly, nameof(ClimateMode.FanOnly))
        .Build();
}
