using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.HaMqttDiscovery;

public static class HaDeviceMapper
{
    private static DiscoveredEnumFeature? MapEnum(
        string stateKey, string displayName, bool isControllable, IReadOnlyCollection<string> vendorValues, ValueMap<string> canonicalMap)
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
            ? new DiscoveredEnumFeature(stateKey, displayName, isControllable, canonicalTokens)
            : null;
    }

    public static TypedDiscoveredDevice Map(
        string sourceId,
        string friendlyName,
        string sourceTopic,
        IReadOnlyList<HaComponentConfig> components,
        IReadOnlyDictionary<string, int>? channelNumbers = null)
    {
        var readingKeys = ReadingStateKeys(components);
        var extraReadings = components.Where(c => IsExtraReading(c, readingKeys)).ToList();
        var extraUnmapped = extraReadings
            .Where(c => c.StateTopic != null)
            .Select(c => UnmappedOf(c, readingKeys[c]))
            .ToList();
        components = components.Where(c => !IsExtraReading(c, readingKeys)).ToList();

        IReadOnlyCollection<DiscoveredUnmappedProperty> Unmapped(params string[] excludedTypes) =>
            [..CollectUnmapped(components, excludedTypes), ..extraUnmapped];

        var hasLight = components.Any(c => c.ComponentType == "light");
        var hasClimate = components.Any(c => c.ComponentType == "climate");
        var hasCover = components.Any(c => c.ComponentType == "cover");
        var hasLock = components.Any(c => c.ComponentType == "lock");
        var hasFan = components.Any(c => c.ComponentType == "fan");
        var switches = components.Where(c => c.ComponentType == "switch").ToList();
        var sensors = components.Where(c => c.ComponentType == "sensor").ToList();
        var binarySensors = components.Where(c => c.ComponentType == "binary_sensor").ToList();
        var numbers = components.Where(c => c.ComponentType == "number").ToList();
        var selects = components.Where(c => c.ComponentType == "select").ToList();

        var hasSmoke = binarySensors.Any(c => string.Equals(c.DeviceClass, "smoke", StringComparison.OrdinalIgnoreCase));
        var hasCO = binarySensors.Any(c => string.Equals(c.DeviceClass, "carbon_monoxide", StringComparison.OrdinalIgnoreCase));
        var hasGas = binarySensors.Any(c => string.Equals(c.DeviceClass, "gas", StringComparison.OrdinalIgnoreCase));
        var hasPowerMetrics = sensors.Any(c => IsPowerMetricClass(c.DeviceClass));

        if (hasLight)
            return MapLight(sourceId, friendlyName, sourceTopic, components.First(c => c.ComponentType == "light"), Unmapped("light"));

        if (hasClimate)
            return MapClimate(sourceId, friendlyName, sourceTopic, components.First(c => c.ComponentType == "climate"), sensors, binarySensors, Unmapped("climate", "sensor", "binary_sensor"));

        if (hasCover)
            return MapCover(sourceId, friendlyName, sourceTopic, components.First(c => c.ComponentType == "cover"), binarySensors, Unmapped("cover", "binary_sensor"));

        if (hasLock)
            return MapLock(sourceId, friendlyName, sourceTopic, components.First(c => c.ComponentType == "lock"), sensors, binarySensors, Unmapped("lock", "sensor", "binary_sensor"));

        if (hasFan)
            return MapFan(sourceId, friendlyName, sourceTopic, components.First(c => c.ComponentType == "fan"), binarySensors, Unmapped("fan", "binary_sensor"));

        if (hasSmoke || hasCO)
            return MapSmokeCoDetector(sourceId, friendlyName, sourceTopic, hasSmoke, hasCO, binarySensors, sensors, Unmapped("binary_sensor", "sensor"));

        if (hasGas)
            return MapGasDetector(sourceId, friendlyName, sourceTopic, binarySensors, sensors, Unmapped("binary_sensor", "sensor"));

        if (switches.Count > 0 && hasPowerMetrics)
            return MapOutlet(sourceId, friendlyName, sourceTopic, switches, sensors, Unmapped("switch", "sensor"), channelNumbers);

        if (switches.Count > 0)
            return MapSwitch(sourceId, friendlyName, sourceTopic, switches, binarySensors, Unmapped("switch", "binary_sensor"), channelNumbers);

        if (sensors.Count > 0 || binarySensors.Count > 0)
            return MapSensor(sourceId, friendlyName, sourceTopic, sensors, binarySensors, Unmapped("sensor", "binary_sensor"));

        if (numbers.Count > 0 || selects.Count > 0)
            return MapUnknownWithControls(sourceId, friendlyName, sourceTopic, numbers, selects, Unmapped("number", "select"));

        return new DiscoveredUnknownDevice(sourceId, friendlyName, sourceTopic, Unmapped());
    }

    private static readonly string[] JsonLightDimmableModes = ["brightness", "color_temp", "hs", "xy", "rgb", "rgbw", "rgbww", "white"];

    public static HaColorFormat JsonLightColorFormat(HaComponentConfig light)
    {
        var modes = light.SupportedColorModes ?? [];
        bool Has(string mode) => modes.Contains(mode, StringComparer.OrdinalIgnoreCase);
        if (Has("rgb") || Has("rgbw") || Has("rgbww")) return HaColorFormat.Rgb;
        if (Has("hs")) return HaColorFormat.HueSaturation;
        if (Has("xy")) return HaColorFormat.Xy;
        return HaColorFormat.None;
    }

    private static DiscoveredLightDevice MapJsonLight(string sourceId, string friendlyName, string sourceTopic, HaComponentConfig light, IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped)
    {
        var writable = light.CommandTopic != null;
        var modes = light.SupportedColorModes ?? [];
        var state = new DiscoveredToggleFeature("state", "State", writable);

        var brightness = light.JsonBrightness || modes.Any(m => JsonLightDimmableModes.Contains(m, StringComparer.OrdinalIgnoreCase))
            ? new DiscoveredNumericFeature("brightness", "Brightness", writable, 0, light.BrightnessScale ?? 255, 1, null)
            : null;
        var colorTemp = modes.Contains("color_temp", StringComparer.OrdinalIgnoreCase)
            ? new DiscoveredNumericFeature("color_temp", "Color Temperature", writable, light.MinMireds, light.MaxMireds, 1, "mired")
            : null;
        var color = JsonLightColorFormat(light) != HaColorFormat.None
            ? new DiscoveredColorFeature(HaStateIngest.RedKey, HaStateIngest.GreenKey, HaStateIngest.BlueKey, "Color", writable)
            : null;
        var effect = light.JsonEffect && light.EffectList is { Count: > 0 } effectList
            ? new DiscoveredEnumFeature("effect", "Effect", writable, effectList.ToArray())
            : null;

        return new DiscoveredLightDevice(sourceId, friendlyName, sourceTopic, state, brightness, colorTemp, color, effect,
            UnmappedProperties: unmapped.Count > 0 ? unmapped : null);
    }

    private static DiscoveredLightDevice MapLight(string sourceId, string friendlyName, string sourceTopic, HaComponentConfig light, IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped)
    {
        if (light.IsJsonSchemaLight)
            return MapJsonLight(sourceId, friendlyName, sourceTopic, light, unmapped);

        var hasCommand = light.CommandTopic != null;
        var state = new DiscoveredToggleFeature("state", "State", hasCommand);

        DiscoveredNumericFeature? brightness = null;
        if (light.BrightnessCommandTopic != null || light.BrightnessStateTopic != null)
            brightness = new DiscoveredNumericFeature("brightness", "Brightness", light.BrightnessCommandTopic != null, 0, light.BrightnessScale ?? 255, 1, null);

        DiscoveredNumericFeature? colorTemp = null;
        if (light.ColorTempCommandTopic != null || light.ColorTempStateTopic != null)
            colorTemp = new DiscoveredNumericFeature("color_temp", "Color Temperature", light.ColorTempCommandTopic != null, light.MinMireds, light.MaxMireds, 1, "mired");

        DiscoveredColorFeature? color = null;
        if (light.ColorCommandTopic != null || light.ColorStateTopic != null)
            color = new DiscoveredColorFeature(HaStateIngest.RedKey, HaStateIngest.GreenKey, HaStateIngest.BlueKey, "Color", light.ColorCommandTopic != null);

        DiscoveredEnumFeature? effect = null;
        if ((light.EffectCommandTopic != null || light.EffectStateTopic != null)
            && light.EffectList is { Count: > 0 } effectList)
        {
            effect = new DiscoveredEnumFeature("effect", "Effect", light.EffectCommandTopic != null, effectList.ToArray());
        }

        return new DiscoveredLightDevice(sourceId, friendlyName, sourceTopic, state, brightness, colorTemp, color, effect,
            UnmappedProperties: unmapped.Count > 0 ? unmapped : null);
    }

    private static DiscoveredClimateDevice MapClimate(string sourceId, string friendlyName, string sourceTopic,
        HaComponentConfig climate, List<HaComponentConfig> sensors, List<HaComponentConfig> binarySensors,
        IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped)
    {
        var fahrenheit = climate.IsFahrenheit;
        var unit = fahrenheit ? "°F" : "°C";
        var minTemp = HaTemperature.RangeToCelsius(climate.MinTemp, fahrenheit);
        var maxTemp = HaTemperature.RangeToCelsius(climate.MaxTemp, fahrenheit);
        var tempStep = fahrenheit ? null : climate.TempStep;
        var currentTemp = new DiscoveredNumericFeature("current_temperature", "Current Temperature", false, minTemp, maxTemp, tempStep, unit);
        DiscoveredNumericFeature? targetTemp = null;
        if (climate.TemperatureCommandTopic != null || climate.TemperatureStateTopic != null)
            targetTemp = new DiscoveredNumericFeature("temperature", "Target Temperature", climate.TemperatureCommandTopic != null, minTemp, maxTemp, tempStep, unit);

        DiscoveredNumericFeature? heatingSetpoint = null;
        if (climate.TemperatureLowCommandTopic != null || climate.TemperatureLowStateTopic != null)
            heatingSetpoint = new DiscoveredNumericFeature("temperature_low", "Heating Setpoint", climate.TemperatureLowCommandTopic != null, minTemp, maxTemp, tempStep, unit);

        DiscoveredNumericFeature? coolingSetpoint = null;
        if (climate.TemperatureHighCommandTopic != null || climate.TemperatureHighStateTopic != null)
            coolingSetpoint = new DiscoveredNumericFeature("temperature_high", "Cooling Setpoint", climate.TemperatureHighCommandTopic != null, minTemp, maxTemp, tempStep, unit);

        DiscoveredEnumFeature? mode = null;
        if (climate.ModeCommandTopic != null || climate.ModeStateTopic != null)
        {
            var modes = climate.Modes ?? ["auto", "cool", "heat", "off"];
            mode = MapEnum("system_mode", "System Mode", climate.ModeCommandTopic != null, modes, HaMqttCanonicalMaps.ClimateMode);
        }

        var batteryLow = FindBinaryFeature(binarySensors, "battery", "battery_low", "Battery Low");

        IReadOnlyCollection<DiscoveredUnmappedProperty>? allUnmapped = null;
        var extraUnmapped = new List<DiscoveredUnmappedProperty>();
        if (climate.FanModeCommandTopic != null || climate.FanModeStateTopic != null)
        {
            extraUnmapped.Add(new DiscoveredUnmappedProperty("fan_mode", "Fan Mode", climate.FanModeCommandTopic != null, "select", null, climate.FanModes ?? ["auto", "low", "medium", "high"], null, "climate fan mode"));
        }

        if (extraUnmapped.Count > 0)
        {
            allUnmapped = unmapped.Count > 0 ? [..unmapped, ..extraUnmapped] : extraUnmapped;
        }
        else if (unmapped.Count > 0)
        {
            allUnmapped = unmapped;
        }

        return new DiscoveredClimateDevice(sourceId, friendlyName, sourceTopic,
            CurrentTemperature: currentTemp,
            TargetTemperature: targetTemp,
            Mode: mode,
            BatteryLow: batteryLow,
            UnmappedProperties: allUnmapped,
            HeatingSetpoint: heatingSetpoint,
            CoolingSetpoint: coolingSetpoint);
    }

    private static DiscoveredCoverDevice MapCover(string sourceId, string friendlyName, string sourceTopic,
        HaComponentConfig cover, List<HaComponentConfig> binarySensors,
        IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped)
    {
        var position = new DiscoveredNumericFeature("position", "Position", cover.SetPositionTopic != null, 0, 100, 1, "%");
        DiscoveredEnumFeature? stateControl = null;
        if (cover.CommandTopic != null)
        {
            var coverPayloads = new[] { cover.PayloadOpen ?? "OPEN", cover.PayloadClose ?? "CLOSE", cover.PayloadStop ?? "STOP" };
            stateControl = MapEnum("state", "State", true, coverPayloads, HaMqttCanonicalMaps.BuildCoverStateMap(coverPayloads));
        }

        var batteryLow = FindBinaryFeature(binarySensors, "battery", "battery_low", "Battery Low");

        return new DiscoveredCoverDevice(sourceId, friendlyName, sourceTopic, position, stateControl,
            BatteryLow: batteryLow,
            UnmappedProperties: unmapped.Count > 0 ? unmapped : null);
    }

    private static DiscoveredLockDevice MapLock(string sourceId, string friendlyName, string sourceTopic,
        HaComponentConfig lock_, List<HaComponentConfig> sensors, List<HaComponentConfig> binarySensors,
        IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped)
    {
        var hasCommand = lock_.CommandTopic != null;
        var payloadLock = lock_.PayloadLock ?? "LOCK";
        var payloadUnlock = lock_.PayloadUnlock ?? "UNLOCK";
        var lockPayloads = new[] { payloadLock, payloadUnlock, "JAMMED" };
        var lockState = MapEnum("lock_state", "Lock State", hasCommand, lockPayloads, HaMqttCanonicalMaps.BuildLockStateMap(lockPayloads))
            ?? new DiscoveredEnumFeature("lock_state", "Lock State", hasCommand, [LockStateTokens.Locked, LockStateTokens.Unlocked, LockStateTokens.Jammed]);

        var batteryLevel = FindNumericSensor(sensors, "battery", "battery", "Battery Level");
        var batteryLow = FindBinaryFeature(binarySensors, "battery", "battery_low", "Battery Low");

        return new DiscoveredLockDevice(sourceId, friendlyName, sourceTopic, lockState, batteryLevel, batteryLow,
            unmapped.Count > 0 ? unmapped : null);
    }

    private static DiscoveredFanDevice MapFan(string sourceId, string friendlyName, string sourceTopic,
        HaComponentConfig fan, List<HaComponentConfig> binarySensors,
        IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped)
    {
        var state = new DiscoveredToggleFeature("state", "State", fan.CommandTopic != null);

        DiscoveredEnumFeature? presetMode = null;
        if ((fan.PresetModeCommandTopic != null || fan.PresetModeStateTopic != null)
            && fan.PresetModes is { Count: > 0 } presetModes)
        {
            presetMode = new DiscoveredEnumFeature("preset_mode", "Preset Mode", fan.PresetModeCommandTopic != null, presetModes.ToArray());
        }

        DiscoveredToggleFeature? oscillating = null;
        var batteryLow = FindBinaryFeature(binarySensors, "battery", "battery_low", "Battery Low");

        DiscoveredNumericFeature? speedPercent = null;
        if (fan.PercentageCommandTopic != null || fan.PercentageStateTopic != null)
        {
            speedPercent = new DiscoveredNumericFeature(
                "fan_speed", "Speed", fan.PercentageCommandTopic != null,
                fan.SpeedRangeMin ?? 1, fan.SpeedRangeMax ?? 100, 1, "%");
        }

        return new DiscoveredFanDevice(sourceId, friendlyName, sourceTopic, state,
            FanMode: null, Oscillating: oscillating, BatteryLow: batteryLow,
            UnmappedProperties: unmapped.Count > 0 ? unmapped : null,
            SpeedPercent: speedPercent,
            PresetMode: presetMode);
    }

    private static DiscoveredSmokeCoDetectorDevice MapSmokeCoDetector(string sourceId, string friendlyName, string sourceTopic,
        bool hasSmoke, bool hasCo,
        List<HaComponentConfig> binarySensors, List<HaComponentConfig> sensors,
        IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped)
    {
        var smoke = hasSmoke ? new DiscoveredToggleFeature("smoke", "Smoke Detected", false) : null;
        var co = hasCo ? new DiscoveredToggleFeature("carbon_monoxide", "CO Detected", false) : null;
        var coPpm = hasCo ? FindNumericSensor(sensors, "carbon_monoxide", "carbon_monoxide_ppm", "CO PPM") : null;
        var testMode = FindBinaryFeature(binarySensors, null, "test", "Test Mode");
        var batteryLevel = FindNumericSensor(sensors, "battery", "battery", "Battery Level");
        var batteryLow = FindBinaryFeature(binarySensors, "battery", "battery_low", "Battery Low");

        return new DiscoveredSmokeCoDetectorDevice(sourceId, friendlyName, sourceTopic, smoke, co, coPpm, testMode, batteryLevel, batteryLow,
            unmapped.Count > 0 ? unmapped : null);
    }

    private static DiscoveredGasDetectorDevice MapGasDetector(string sourceId, string friendlyName, string sourceTopic,
        List<HaComponentConfig> binarySensors, List<HaComponentConfig> sensors,
        IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped)
    {
        var gas = FindBinaryFeature(binarySensors, "gas", "gas", "Gas Detected")
                  ?? new DiscoveredToggleFeature("gas", "Gas Detected", false);
        var testMode = FindBinaryFeature(binarySensors, null, "test", "Test Mode");
        var batteryLevel = FindNumericSensor(sensors, "battery", "battery", "Battery Level");
        var batteryLow = FindBinaryFeature(binarySensors, "battery", "battery_low", "Battery Low");

        return new DiscoveredGasDetectorDevice(sourceId, friendlyName, sourceTopic,
            GasDetected: gas,
            TestMode: testMode,
            BatteryLevel: batteryLevel,
            BatteryLow: batteryLow,
            UnmappedProperties: unmapped.Count > 0 ? unmapped : null);
    }

    private static DiscoveredOutletDevice MapOutlet(string sourceId, string friendlyName, string sourceTopic,
        List<HaComponentConfig> switches, List<HaComponentConfig> sensors,
        IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped, IReadOnlyDictionary<string, int>? channelNumbers)
    {
        var channels = BuildSwitchChannels(switches, channelNumbers);
        var power = FindNumericSensor(sensors, "power", "power", "Power");
        var voltage = FindNumericSensor(sensors, "voltage", "voltage", "Voltage");
        var current = FindNumericSensor(sensors, "current", "current", "Current");
        var energy = FindNumericSensor(sensors, "energy", "energy", "Energy");

        return new DiscoveredOutletDevice(sourceId, friendlyName, sourceTopic, channels, power, voltage, current, energy,
            unmapped.Count > 0 ? unmapped : null);
    }

    private static DiscoveredSwitchDevice MapSwitch(string sourceId, string friendlyName, string sourceTopic,
        List<HaComponentConfig> switches, List<HaComponentConfig> binarySensors,
        IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped, IReadOnlyDictionary<string, int>? channelNumbers)
    {
        var channels = BuildSwitchChannels(switches, channelNumbers);

        var batteryLowSensor = binarySensors.FirstOrDefault(s => string.Equals(s.DeviceClass, "battery", StringComparison.OrdinalIgnoreCase));
        IReadOnlyCollection<DiscoveredUnmappedProperty>? allUnmapped = null;
        if (batteryLowSensor is not null)
        {
            var batteryEntry = new DiscoveredUnmappedProperty("battery_low", "Battery Low", false, "binary_sensor", null, null, null, null);
            allUnmapped = unmapped.Count > 0 ? [..unmapped, batteryEntry] : [batteryEntry];
        }
        else if (unmapped.Count > 0)
        {
            allUnmapped = unmapped;
        }

        return new DiscoveredSwitchDevice(sourceId, friendlyName, sourceTopic, channels,
            Backlight: null, PowerOnBehavior: null,
            UnmappedProperties: allUnmapped);
    }

    private static DiscoveredSensorDevice MapSensor(string sourceId, string friendlyName, string sourceTopic,
        List<HaComponentConfig> sensors, List<HaComponentConfig> binarySensors,
        IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped)
    {
        var temp = FindNumericSensor(sensors, "temperature", "temperature", "Temperature");
        var humidity = FindNumericSensor(sensors, "humidity", "humidity", "Humidity");
        var illuminance = FindNumericSensor(sensors, "illuminance", "illuminance", "Illuminance");
        var motion = FindBinaryFeature(binarySensors, "motion", "motion", "Motion Detected");
        var batteryLow = FindBinaryFeature(binarySensors, "battery", "battery_low", "Battery Low");
        var batteryLevel = FindNumericSensor(sensors, "battery", "battery", "Battery Level");

        var contactOpen = FindBinaryFeature(binarySensors, "door", "contact", "Contact Open")
                       ?? FindBinaryFeature(binarySensors, "window", "contact", "Contact Open")
                       ?? FindBinaryFeature(binarySensors, "opening", "contact", "Contact Open")
                       ?? FindBinaryFeature(binarySensors, "garage_door", "contact", "Contact Open");

        var co2 = FindNumericSensor(sensors, "carbon_dioxide", "carbon_dioxide", "CO2");
        var voc = FindNumericSensor(sensors, "volatile_organic_compounds", "volatile_organic_compounds", "VOC");
        var pm1 = FindNumericSensor(sensors, "pm1", "pm1", "PM1");
        var pm25 = FindNumericSensor(sensors, "pm25", "pm25", "PM2.5");
        var pm10 = FindNumericSensor(sensors, "pm10", "pm10", "PM10");
        var aqi = FindNumericSensor(sensors, "aqi", "aqi", "Air Quality Index");
        var noise = FindNumericSensor(sensors, "sound_pressure", "sound_pressure", "Noise");
        var power = FindNumericSensor(sensors, "power", "power", "Power");
        var energy = FindNumericSensor(sensors, "energy", "energy", "Energy");
        var voltage = FindNumericSensor(sensors, "voltage", "voltage", "Voltage");
        var current = FindNumericSensor(sensors, "current", "current", "Current");

        var occupancyDetected = FindBinaryFeature(binarySensors, "occupancy", "occupancy", "Occupancy Detected");
        var presenceDetected = FindBinaryFeature(binarySensors, "presence", "presence", "Presence Detected");
        var leakDetected = FindBinaryFeature(binarySensors, "moisture", "moisture", "Leak Detected");
        var vibrationDetected = FindBinaryFeature(binarySensors, "vibration", "vibration", "Vibration Detected");
        var tamperDetected = FindBinaryFeature(binarySensors, "tamper", "tamper", "Tamper Detected");

        IReadOnlyCollection<DiscoveredUnmappedProperty>? allUnmapped = unmapped.Count > 0 ? unmapped : null;

        return new DiscoveredSensorDevice(sourceId, friendlyName, sourceTopic,
            temp, humidity, illuminance,
            MotionDetected: motion,
            BatteryLow: batteryLow,
            BatteryLevel: batteryLevel,
            UnmappedProperties: allUnmapped,
            ContactOpen: contactOpen,
            Co2: co2,
            Voc: voc,
            Pm1: pm1,
            Pm25: pm25,
            Pm10: pm10,
            Formaldehyde: null,
            AirQualityIndex: aqi,
            SoilMoisture: null,
            Noise: noise,
            UvIndex: null,
            Power: power,
            Energy: energy,
            Voltage: voltage,
            Current: current,
            OccupancyDetected: occupancyDetected,
            PresenceDetected: presenceDetected,
            LeakDetected: leakDetected,
            VibrationDetected: vibrationDetected,
            TamperDetected: tamperDetected,
            GasDetected: null);
    }

    private static DiscoveredUnknownDevice MapUnknownWithControls(
        string sourceId, string friendlyName, string sourceTopic,
        List<HaComponentConfig> numbers, List<HaComponentConfig> selects,
        IReadOnlyCollection<DiscoveredUnmappedProperty> unmapped)
    {
        var controlProperties = new List<DiscoveredUnmappedProperty>();

        foreach (var number in numbers.Where(c => c.StateTopic != null))
        {
            var prop = new DiscoveredUnmappedProperty(
                GetStateKey(number),
                number.Name ?? number.ObjectId,
                number.CommandTopic != null,
                "number",
                null,
                null,
                number.UnitOfMeasurement,
                $"number/{number.ObjectId} (min={number.MinValue}, max={number.MaxValue}, step={number.Step})");
            controlProperties.Add(prop);
        }

        foreach (var select in selects.Where(c => c.StateTopic != null))
        {
            var prop = new DiscoveredUnmappedProperty(
                GetStateKey(select),
                select.Name ?? select.ObjectId,
                select.CommandTopic != null,
                "select",
                null,
                select.Options ?? [],
                null,
                $"select/{select.ObjectId}");
            controlProperties.Add(prop);
        }

        var allUnmapped = controlProperties.Count > 0
            ? unmapped.Count > 0
                ? [..controlProperties, ..unmapped]
                : controlProperties
            : unmapped.Count > 0
                ? unmapped
                : null;

        return new DiscoveredUnknownDevice(sourceId, friendlyName, sourceTopic, allUnmapped);
    }

    private static List<DiscoveredSwitchChannel> BuildSwitchChannels(List<HaComponentConfig> switches, IReadOnlyDictionary<string, int>? channelNumbers)
    {
        var channels = new List<DiscoveredSwitchChannel>();
        foreach (var sw in switches)
        {
            var identity = HaDeviceRegistry.ChannelIdentity(sw);
            if (channelNumbers is null || !channelNumbers.TryGetValue(identity, out var number)) continue;
            var stateKey = number == 1 ? "state" : $"state_l{number}";
            var label = sw.Name ?? $"Channel {number}";
            channels.Add(new DiscoveredSwitchChannel(number, label, stateKey, sw.CommandTopic is not null)
            {
                SourceId = identity
            });
        }
        return channels;
    }

    private static DiscoveredNumericFeature? FindNumericSensor(List<HaComponentConfig> sensors, string? deviceClass, string stateKey, string displayName)
    {
        HaComponentConfig? sensor;
        if (deviceClass != null)
            sensor = sensors.FirstOrDefault(s => string.Equals(s.DeviceClass, deviceClass, StringComparison.OrdinalIgnoreCase));
        else
            sensor = sensors.FirstOrDefault();

        if (sensor == null) return null;
        return new DiscoveredNumericFeature(stateKey, displayName, false, null, null, null, sensor.UnitOfMeasurement);
    }

    private static DiscoveredToggleFeature? FindBinaryFeature(List<HaComponentConfig> binarySensors, string? deviceClass, string stateKey, string displayName)
    {
        HaComponentConfig? sensor;
        if (deviceClass != null)
            sensor = binarySensors.FirstOrDefault(s => string.Equals(s.DeviceClass, deviceClass, StringComparison.OrdinalIgnoreCase));
        else
            sensor = binarySensors.FirstOrDefault();

        if (sensor == null) return null;
        return new DiscoveredToggleFeature(stateKey, displayName, false);
    }

    private static bool IsPowerMetricClass(string? deviceClass) =>
        deviceClass is not null &&
        (deviceClass.Equals("power", StringComparison.OrdinalIgnoreCase) ||
         deviceClass.Equals("energy", StringComparison.OrdinalIgnoreCase) ||
         deviceClass.Equals("voltage", StringComparison.OrdinalIgnoreCase) ||
         deviceClass.Equals("current", StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyCollection<DiscoveredUnmappedProperty> CollectUnmapped(IReadOnlyList<HaComponentConfig> components, params string[] excludedTypes)
    {
        var excluded = new HashSet<string>(excludedTypes, StringComparer.OrdinalIgnoreCase);
        return BuildUnmappedFromComponents(components.Where(c => !excluded.Contains(c.ComponentType)).ToList());
    }

    private static IReadOnlyCollection<DiscoveredUnmappedProperty> BuildUnmappedFromComponents(IReadOnlyList<HaComponentConfig> components) =>
        components
            .Where(c => c.StateTopic != null)
            .Select(c => UnmappedOf(c, GetStateKey(c)))
            .ToList();

    private static DiscoveredUnmappedProperty UnmappedOf(HaComponentConfig c, string stateKey) =>
        new(stateKey, c.Name ?? c.ObjectId, c.CommandTopic != null, c.ComponentType, null, null, c.UnitOfMeasurement,
            $"{c.ComponentType}/{c.ObjectId}");

    public static IReadOnlyDictionary<HaComponentConfig, string> ReadingStateKeys(IReadOnlyList<HaComponentConfig> components)
    {
        var keys = new Dictionary<HaComponentConfig, string>(ReferenceEqualityComparer.Instance);
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var readings = components
            .Where(IsReading)
            .OrderBy(c => c.ComponentType == "sensor" && PowerMetricKeys.Contains(GetStateKey(c)) ? 0 : 1)
            .ThenBy(c => c.ComponentType, StringComparer.Ordinal)
            .ThenBy(HaDeviceRegistry.ChannelIdentity, StringComparer.OrdinalIgnoreCase);
        foreach (var reading in readings)
        {
            var key = GetStateKey(reading);
            if (!claimed.Add(key))
            {
                key = $"{key}_{reading.ObjectId}";
                claimed.Add(key);
            }
            keys[reading] = key;
        }
        return keys;
    }

    private static readonly HashSet<string> PowerMetricKeys = new(StringComparer.OrdinalIgnoreCase) { "power", "energy", "current", "voltage" };

    private static bool IsReading(HaComponentConfig component) =>
        component.ComponentType is "sensor" or "binary_sensor";

    private static bool IsExtraReading(HaComponentConfig component, IReadOnlyDictionary<HaComponentConfig, string> readingKeys) =>
        readingKeys.TryGetValue(component, out var key) && !string.Equals(key, GetStateKey(component), StringComparison.OrdinalIgnoreCase);

    public static string GetStateKey(HaComponentConfig component, int channelIndex = 0)
    {
        return component.ComponentType switch
        {
            "switch" => channelIndex == 0 ? "state" : $"state_l{channelIndex + 1}",
            "binary_sensor" => component.DeviceClass switch
            {
                "motion"                           => "motion",
                "occupancy"                        => "occupancy",
                "presence"                         => "presence",
                "door" or "window" or "opening" or "garage_door" => "contact",
                "gas"                              => "gas",
                "smoke"                            => "smoke",
                "carbon_monoxide"                  => "carbon_monoxide",
                "battery"                          => "battery_low",
                "moisture"                         => "moisture",
                "vibration"                        => "vibration",
                "tamper"                           => "tamper",
                _                                  => component.DeviceClass ?? component.ObjectId
            },
            "sensor" => component.DeviceClass switch
            {
                "temperature"                  => "temperature",
                "humidity"                     => "humidity",
                "illuminance"                  => "illuminance",
                "power"                        => "power",
                "energy"                       => "energy",
                "voltage"                      => "voltage",
                "current"                      => "current",
                "battery"                      => "battery",
                "carbon_dioxide"               => "carbon_dioxide",
                "volatile_organic_compounds"   => "volatile_organic_compounds",
                "pm1"                          => "pm1",
                "pm25"                         => "pm25",
                "pm10"                         => "pm10",
                "aqi"                          => "aqi",
                "sound_pressure"               => "sound_pressure",
                _                              => component.DeviceClass ?? component.ObjectId
            },
            "climate" => "system_mode",
            "cover" => "state",
            "lock" => "lock_state",
            "fan" => "state",
            "number" => component.ObjectId,
            "select" => component.ObjectId,
            _ => component.ObjectId
        };
    }
}
