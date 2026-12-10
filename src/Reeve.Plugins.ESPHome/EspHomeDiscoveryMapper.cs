using Google.Protobuf;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Units;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.ESPHome;

public static class EspHomeDiscoveryMapper
{
    private const string StateLabel = "State";
    private const string StateKey = "state";

    public const string SwitchesEntityId = "#switches";

    private static readonly string[] LockStateNames = { "Locked", "Unlocked", "Jammed" };

    public static string SwitchesSourceId(string nodeId) => $"{nodeId}/{SwitchesEntityId}";

    public static IReadOnlyList<TypedDiscoveredDevice> MapEntitiesToDevices(
        IEnumerable<IMessage> entities, string sourceId, string? nodeName, IReadOnlyDictionary<string, int> switchNumbers)
    {
        var all = entities.ToArray();
        var result = all.Where(e => e is not ListEntitiesSwitchResponse)
            .Select(e => MapEntityToDevice(e, sourceId))
            .OfType<TypedDiscoveredDevice>().ToList();

        var numbered = all.OfType<ListEntitiesSwitchResponse>()
            .Where(e => switchNumbers.ContainsKey(e.ObjectId))
            .OrderBy(e => switchNumbers[e.ObjectId])
            .ToArray();
        if (numbered.Length == 0) return result;

        var newId = SwitchesSourceId(sourceId);
        var channels = numbered.Select(e => new DiscoveredSwitchChannel(
            switchNumbers[e.ObjectId], e.Name, CanonicalPropertyKey.Format("switch", switchNumbers[e.ObjectId], "isOn"), true)
        { SourceId = e.ObjectId }).ToArray();
        var replacements = numbered.Select(e => new SourceChannelReplacement($"{sourceId}/{e.ObjectId}", null, newId, switchNumbers[e.ObjectId])
        { OldChannelNumber = 0 }).ToArray();
        result.Add(new DiscoveredSwitchDevice(newId, string.IsNullOrWhiteSpace(nodeName) ? numbered[0].Name : nodeName, sourceId, channels)
        { Replacements = replacements });
        return result;
    }

    public static TypedDiscoveredDevice? MapEntityToDevice(IMessage entity, string sourceId)
    {
        var objectId = GetObjectId(entity);
        if (objectId == null) return null;

        var deviceSourceId = $"{sourceId}/{objectId}";
        var name = GetName(entity);

        return entity switch
        {
            ListEntitiesLightResponse light => MapLight(deviceSourceId, name, sourceId, light),

            ListEntitiesSwitchResponse => null,

            ListEntitiesBinarySensorResponse bs => MapBinarySensor(deviceSourceId, name, sourceId, bs),

            ListEntitiesSensorResponse s => MapSensor(deviceSourceId, name, sourceId, s),

            ListEntitiesClimateResponse c => MapClimate(deviceSourceId, name, sourceId, c),

            ListEntitiesCoverResponse cv => new DiscoveredCoverDevice(
                deviceSourceId, name, sourceId,
                new DiscoveredNumericFeature("position", "Position", cv.SupportsPosition, 0, 100, 1, "%"),
                new DiscoveredEnumFeature(EspHomeStateValues.CoverOperationKey, StateLabel, true,
                    cv.SupportsStop
                        ? [CoverStateTokens.Open, CoverStateTokens.Close, CoverStateTokens.Stop]
                        : [CoverStateTokens.Open, CoverStateTokens.Close]),
                TiltPercent: cv.SupportsTilt
                    ? new DiscoveredNumericFeature(EspHomeStateValues.CoverTiltKey, "Tilt", true, 0, 100, 1, "%")
                    : null),

            ListEntitiesFanResponse f => new DiscoveredFanDevice(
                deviceSourceId, name, sourceId,
                new DiscoveredToggleFeature(StateKey, StateLabel, true),
                FanMode: null,
                SpeedPercent: HasSpeedLevels(f)
                    ? new DiscoveredNumericFeature(EspHomeStateValues.FanSpeedPercentKey, "Speed", true, 0, 100, 1, "%")
                    : null,
                PresetMode: f.SupportedPresetModes.Count > 0
                    ? new DiscoveredEnumFeature("preset_mode", "Preset Mode", true, f.SupportedPresetModes.ToArray())
                    : null),

            ListEntitiesLockResponse => new DiscoveredLockDevice(
                deviceSourceId, name, sourceId,
                MapEnum(StateKey, StateLabel, LockStateNames, EspHomeCanonicalMaps.LockState)
                    ?? new DiscoveredEnumFeature(StateKey, StateLabel, true, new[] { LockStateTokens.Locked, LockStateTokens.Unlocked })),

            _ => null
        };
    }

    private static DiscoveredLightDevice MapLight(string deviceSourceId, string name, string sourceId, ListEntitiesLightResponse light)
    {
        var brightness = light.SupportedColorModes.Any(mode => mode is not (ColorMode.Unknown or ColorMode.OnOff))
            ? new DiscoveredNumericFeature(
                "brightness", "Brightness", true,
                UnitConverters.VendorBrightnessToPercent(0, ESPHomeBrightnessVendorMax),
                UnitConverters.VendorBrightnessToPercent(1, ESPHomeBrightnessVendorMax),
                Step: null, Unit: null)
            : null;

        DiscoveredNumericFeature? colorTemp = null;
        if (light.MinMireds > 0 || light.MaxMireds > 0)
        {
            double? minKelvin = light.MaxMireds > 0 ? UnitConverters.MiredsToKelvin(light.MaxMireds) : null;
            double? maxKelvin = light.MinMireds > 0 ? UnitConverters.MiredsToKelvin(light.MinMireds) : null;
            colorTemp = new DiscoveredNumericFeature(
                "color_temperature", "Color Temperature", true, minKelvin, maxKelvin, Step: null, Unit: null);
        }

        DiscoveredEnumFeature? effect = null;
        if (light.Effects.Count > 0)
        {
            effect = new DiscoveredEnumFeature("effect", "Effect", true, light.Effects.ToArray());
        }

        DiscoveredColorFeature? color = null;
        if (light.SupportedColorModes.Any(IsRgbColorMode))
        {
            color = new DiscoveredColorFeature("red", "green", "blue", "Color", IsControllable: true);
        }

        return new DiscoveredLightDevice(
            deviceSourceId, name, sourceId,
            new DiscoveredToggleFeature(StateKey, StateLabel, true),
            brightness, colorTemp, Color: color, Effect: effect);
    }

    internal static bool IsRgbColorMode(ColorMode mode) => mode is
        ColorMode.Rgb or ColorMode.RgbWhite or ColorMode.RgbColorTemperature or ColorMode.RgbColdWarmWhite;

    private static DiscoveredClimateDevice MapClimate(string deviceSourceId, string name, string sourceId, ListEntitiesClimateResponse climate)
    {
        var mode = MapEnum("mode", "Mode", climate.SupportedModes.Select(m => m.ToString()).ToArray(), EspHomeCanonicalMaps.ClimateMode);

        var twoPoint = UsesTwoPointTarget(climate);
        var target = twoPoint
            ? null
            : new DiscoveredNumericFeature("target_temperature", "Target Temperature", true);

        DiscoveredNumericFeature? heatingSetpoint = null;
        DiscoveredNumericFeature? coolingSetpoint = null;
        if (twoPoint)
        {
            var unit = climate.TemperatureUnit;
            heatingSetpoint = new DiscoveredNumericFeature(
                "target_temperature_low", "Heating Setpoint", true,
                TemperatureBound(climate.VisualMinTemperature, unit), TemperatureBound(climate.VisualMaxTemperature, unit),
                TemperatureStep(climate.VisualTargetTemperatureStep, unit));
            coolingSetpoint = new DiscoveredNumericFeature(
                "target_temperature_high", "Cooling Setpoint", true,
                TemperatureBound(climate.VisualMinTemperature, unit), TemperatureBound(climate.VisualMaxTemperature, unit),
                TemperatureStep(climate.VisualTargetTemperatureStep, unit));
        }

        return new DiscoveredClimateDevice(
            deviceSourceId, name, sourceId,
            CurrentTemperature: SupportsCurrentTemperature(climate)
                ? new DiscoveredNumericFeature("current_temperature", "Current Temperature", false)
                : null,
            TargetTemperature: target,
            Mode: mode,
            HeatingSetpoint: heatingSetpoint,
            CoolingSetpoint: coolingSetpoint);
    }

    private const uint ClimateSupportsCurrentTemperature = 1u << 0;
    private const uint ClimateSupportsTwoPointTargetTemperature = 1u << 1;
    private const uint ClimateRequiresTwoPointTargetTemperature = 1u << 2;

    private static uint ClimateFeatureFlags(ListEntitiesClimateResponse climate) =>
        climate.FeatureFlags != 0
            ? climate.FeatureFlags
            : (climate.SupportsCurrentTemperature ? ClimateSupportsCurrentTemperature : 0u)
              | (climate.SupportsTwoPointTargetTemperature ? ClimateRequiresTwoPointTargetTemperature : 0u);

    internal static bool SupportsCurrentTemperature(ListEntitiesClimateResponse climate) =>
        (ClimateFeatureFlags(climate) & ClimateSupportsCurrentTemperature) != 0;

    internal static bool UsesTwoPointTarget(ListEntitiesClimateResponse climate) =>
        (ClimateFeatureFlags(climate) & (ClimateSupportsTwoPointTargetTemperature | ClimateRequiresTwoPointTargetTemperature)) != 0;

    internal static bool HasSpeedLevels(ListEntitiesFanResponse fan) => fan.SupportsSpeed && fan.SupportedSpeedCount > 0;

    private static double? TemperatureBound(float value, TemperatureUnit unit) =>
        value != 0f ? EspHomeTemperatureUnits.ToCelsius(value, unit) : null;

    private static double? TemperatureStep(float value, TemperatureUnit unit) =>
        value > 0f ? EspHomeTemperatureUnits.StepToCelsius(value, unit) : null;

    private static TypedDiscoveredDevice MapBinarySensor(string deviceSourceId, string name, string sourceId, ListEntitiesBinarySensorResponse bs)
    {
        var toggle = new DiscoveredToggleFeature(StateKey, StateLabel, false);
        return bs.DeviceClass switch
        {
            "motion"    => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, MotionDetected: toggle),
            "occupancy" => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, OccupancyDetected: toggle),
            "presence"  => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, PresenceDetected: toggle),
            "moisture"  => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, LeakDetected: toggle),
            "vibration" => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, VibrationDetected: toggle),
            "tamper"    => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, TamperDetected: toggle),
            "door" or "window" or "opening" or "garage_door"
                        => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, ContactOpen: toggle),
            "gas"             => new DiscoveredGasDetectorDevice(deviceSourceId, name, sourceId, GasDetected: toggle),
            "smoke"           => new DiscoveredSmokeCoDetectorDevice(deviceSourceId, name, sourceId, Smoke: toggle),
            "carbon_monoxide" => new DiscoveredSmokeCoDetectorDevice(deviceSourceId, name, sourceId, CarbonMonoxide: toggle),
            _ => new DiscoveredUnknownDevice(deviceSourceId, name, sourceId, [new DiscoveredUnmappedProperty(StateKey, name, false, "binary_sensor")])
        };
    }

    private static TypedDiscoveredDevice MapSensor(string deviceSourceId, string name, string sourceId, ListEntitiesSensorResponse s)
    {
        var stateKey = GetSensorStateKey(s.DeviceClass);
        var numeric = new DiscoveredNumericFeature(stateKey, name, false, Unit: s.UnitOfMeasurement);
        return s.DeviceClass switch
        {
            "temperature"              => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Temperature: numeric),
            "humidity"                 => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Humidity: numeric),
            "illuminance"              => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Illuminance: numeric),
            "battery"                  => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, BatteryLevel: numeric),
            "carbon_dioxide"           => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Co2: numeric),
            "volatile_organic_compounds" => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Voc: numeric),
            "pm1"                      => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Pm1: numeric),
            "pm25"                     => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Pm25: numeric),
            "pm10"                     => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Pm10: numeric),
            "aqi"                      => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, AirQualityIndex: numeric),
            "sound_pressure"           => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Noise: numeric),
            "power"                    => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Power: numeric),
            "energy"                   => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Energy: numeric),
            "voltage"                  => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Voltage: numeric),
            "current"                  => new DiscoveredSensorDevice(deviceSourceId, name, sourceId, Current: numeric),
            _                          => new DiscoveredUnknownDevice(deviceSourceId, name, sourceId, [new DiscoveredUnmappedProperty(stateKey, name, false, "sensor", Unit: s.UnitOfMeasurement)])
        };
    }

    private static DiscoveredEnumFeature? MapEnum(
        string stateKey, string displayName, IReadOnlyCollection<string> vendorValues, ValueMap<string> canonicalMap)
    {
        var canonicalTokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var vendorValue in vendorValues)
        {
            if (canonicalMap.TryMap(vendorValue, out var canonical) && seen.Add(canonical))
            {
                canonicalTokens.Add(canonical);
            }
        }

        return canonicalTokens.Count > 0
            ? new DiscoveredEnumFeature(stateKey, displayName, true, canonicalTokens)
            : null;
    }

    private const int ESPHomeBrightnessVendorMax = 1;

    private static readonly HashSet<string> SemanticSensorClasses = new()
    {
        "temperature", "humidity", "illuminance", "battery",
        "carbon_dioxide", "volatile_organic_compounds", "pm1", "pm25", "pm10", "aqi",
        "sound_pressure",
        "power", "energy", "voltage", "current",
    };

    public static string GetSensorStateKey(string? deviceClass) =>
        deviceClass != null && SemanticSensorClasses.Contains(deviceClass) ? deviceClass : StateKey;

    public static string GetName(IMessage entity) => entity switch
    {
        ListEntitiesBinarySensorResponse m => m.Name,
        ListEntitiesCoverResponse m => m.Name,
        ListEntitiesFanResponse m => m.Name,
        ListEntitiesLightResponse m => m.Name,
        ListEntitiesSensorResponse m => m.Name,
        ListEntitiesSwitchResponse m => m.Name,
        ListEntitiesTextSensorResponse m => m.Name,
        ListEntitiesClimateResponse m => m.Name,
        ListEntitiesLockResponse m => m.Name,
        _ => "Unknown"
    };

    internal const int MaxObjectIdLength = 128;

    // ESPHome derives object ids from entity names as snake_case [a-z0-9_-]; upper case is tolerated for older firmware.
    // Anything else (notably '/', ':' or '#') could forge another device's source id, so such entities are skipped.
    internal static bool IsValidObjectId(string objectId) =>
        objectId.Length is > 0 and <= MaxObjectIdLength
        && objectId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    public static string? GetObjectId(IMessage entity) => entity switch
    {
        ListEntitiesBinarySensorResponse m => m.ObjectId,
        ListEntitiesCoverResponse m => m.ObjectId,
        ListEntitiesFanResponse m => m.ObjectId,
        ListEntitiesLightResponse m => m.ObjectId,
        ListEntitiesSensorResponse m => m.ObjectId,
        ListEntitiesSwitchResponse m => m.ObjectId,
        ListEntitiesTextSensorResponse m => m.ObjectId,
        ListEntitiesClimateResponse m => m.ObjectId,
        ListEntitiesLockResponse m => m.ObjectId,
        _ => null
    };
}
