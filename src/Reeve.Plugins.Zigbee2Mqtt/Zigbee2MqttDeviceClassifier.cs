using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using static Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttFeatures;
using static Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttJsonReader;
using static Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttKeys;
using FlatExpose = Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttPlugin.FlatExpose;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal static class Zigbee2MqttDeviceClassifier
{
    private delegate TypedDiscoveredDevice DeviceMapper(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes);

    private static readonly HashSet<string> VacuumStateValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "cleaning", "clean", "docked", "charging", "returning", "return", "go_home", "paused", "standby",
    };

    private static readonly (Func<List<FlatExpose>, bool> Matches, DeviceMapper Map)[] Rules =
    [
        (IsLight, MapLight),
        (HasThermostatSetpoint, MapClimate),
        (IsVacuum, MapVacuum),
        (IsValve, MapValve),
        (IsCover, MapCover),
        (IsSiren, MapSiren),
        (IsLock, MapLock),
        (IsFan, MapFan),
        (IsWaterHeater, MapWaterHeater),
        (IsHumidifier, MapHumidifier),
        (IsMediaPlayer, MapMediaPlayer),
        (IsSmokeCoDetector, MapSmokeCoDetector),
        (IsGasDetector, MapGasDetector),
        (IsOutlet, MapOutlet),
        (IsSwitch, MapSwitch),
        (IsSensor, MapSensor),
        (IsAlarmControlPanel, MapAlarmControlPanel),
        (IsSceneController, MapSceneController),
    ];

    internal static TypedDiscoveredDevice? Parse(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var type = TryReadString(element, "type");

        var sourceId = TryReadString(element, "ieee_address") ?? TryReadString(element, FriendlyNameKey);
        var sourceTopic = TryReadString(element, FriendlyNameKey) ?? sourceId;
        if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(sourceTopic))
        {
            return null;
        }

        if (string.Equals(type, "Coordinator", StringComparison.OrdinalIgnoreCase))
        {
            var swBuildId = TryReadString(element, "software_build_id");
            var nwkAddr = TryReadString(element, "network_address");

            return new DiscoveredCoordinatorDevice(
                sourceId.Trim(),
                sourceTopic.Trim(),
                sourceTopic.Trim(),
                FirmwareVersion: swBuildId != null ? new DiscoveredTextFeature("software_build_id", "Firmware Version", false) : null,
                NetworkAddress: nwkAddr != null ? new DiscoveredTextFeature("network_address", "Network Address", false) : null);
        }

        var flatExposes = new List<FlatExpose>();
        if (element.TryGetProperty("definition", out var definition) &&
            definition.ValueKind == JsonValueKind.Object &&
            definition.TryGetProperty("exposes", out var exposes))
        {
            Zigbee2MqttExposeParser.ParseFlatExposesRecursive(exposes, flatExposes);
        }

        var discovered = Classify(sourceId.Trim(), sourceTopic.Trim(), sourceTopic.Trim(), flatExposes);

        return discovered;
    }

    internal static TypedDiscoveredDevice Classify(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        foreach (var (matches, map) in Rules)
        {
            if (matches(exposes))
            {
                return map(sourceId, friendlyName, sourceTopic, exposes);
            }
        }

        return new DiscoveredUnknownDevice(sourceId, friendlyName, sourceTopic, MapUnmapped(exposes));
    }

    private static bool IsLight(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == "brightness" || e.Property == "color_temp" || IsColorComposite(e));

    private static bool HasThermostatSetpoint(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == LocalTemperatureKey)
        && exposes.Any(e => e.Property is OccupiedHeatingSetpointKey or "current_heating_setpoint");

    private static bool IsVacuum(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == StateKey && e.Values != null &&
            e.Values.Any(v => VacuumStateValues.Contains(v)));

    private static bool IsValve(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == StateKey && e.Values != null &&
            (e.Values.Contains("OPEN", StringComparer.OrdinalIgnoreCase) || e.Values.Contains("CLOSE", StringComparer.OrdinalIgnoreCase)) &&
            !e.Values.Contains("STOP", StringComparer.OrdinalIgnoreCase));

    private static bool IsCover(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == PositionKey) && !exposes.Any(e => e.Property == LocalTemperatureKey);

    private static bool IsSiren(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == "alarm")
        || exposes.Any(e => e.Property == WarningKey || e.Name == WarningKey);

    private static bool IsLock(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == "lock_state");

    private static bool IsFan(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == "fan_mode");

    private static bool HasStateExpose(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == StateKey || e.Name == StateKey);

    private static bool IsWaterHeater(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == TemperatureKey && e.IsControllable)
        && HasStateExpose(exposes)
        && exposes.Any(e => e.Property == "away_mode" || e.Property == "operation_mode"
                            || (e.Property == "mode" && e.IsControllable))
        && !HasThermostatSetpoint(exposes)
        && !exposes.Any(e => e.Property == HumidityKey || e.Property == TargetHumidityKey);

    private static bool IsHumidifier(List<FlatExpose> exposes) =>
        exposes.Any(e => (e.Property == TargetHumidityKey || e.Property == HumidityKey) && e.IsControllable)
        && HasStateExpose(exposes)
        && !exposes.Any(e => e.Property == LocalTemperatureKey);

    private static bool IsMediaPlayer(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property is "media_state" or "media_player" or "playback");

    private static bool IsSmokeCoDetector(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == "smoke" || e.Property == "carbon_monoxide");

    private static bool IsGasDetector(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == "gas");

    private static bool IsOutlet(List<FlatExpose> exposes) =>
        HasStateExpose(exposes) &&
        exposes.Any(e => e.Property == PowerKey || e.Property == VoltageKey || e.Property == CurrentKey || e.Property == EnergyKey);

    private static bool IsSwitch(List<FlatExpose> exposes) =>
        exposes.Any(IsGangExpose);

    private static bool IsSensor(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property is TemperatureKey or HumidityKey or "illuminance" or "occupancy"
            or "contact" or "co2" or "voc" or "pm25" or "pm10" or "pm1" or "formaldehyd"
            or "formaldehyde" or "soil_moisture" or "noise" or PowerKey or EnergyKey or VoltageKey
            or CurrentKey or "presence" or "motion" or "water_leak" or "vibration" or "tamper");

    private static bool IsAlarmControlPanel(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == ArmModeKey || e.Name == ArmModeKey);

    private static bool IsSceneController(List<FlatExpose> exposes) =>
        exposes.Any(e => e.Property == "action");

    private static DiscoveredLightDevice MapLight(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var state = ConsumeToggle(exposes, StateKey, StateLabel) ?? new DiscoveredToggleFeature(StateKey, StateLabel, true);
        var brightness = ConsumeBrightnessNumeric(exposes);
        var colorTemp = ConsumeColorTempNumeric(exposes);
        var effect = ConsumeEffect(exposes);

        var color = ConsumeColor(exposes);

        var transition = ConsumeNumeric(exposes, "transition", "Transition");

        DiscoveredEnumFeature? colorMode = null;
        var colorModeExpose = exposes.FirstOrDefault(e => e.Property == "color_mode" && !e.Consumed);
        if (colorModeExpose != null)
        {
            colorModeExpose.Consumed = true;
            var modes = colorModeExpose.Values?.ToArray() ?? [];
            colorMode = new DiscoveredEnumFeature(
                colorModeExpose.Property!, colorModeExpose.Label ?? "Color Mode",
                colorModeExpose.IsControllable, modes);
        }

        return new DiscoveredLightDevice(sourceId, friendlyName, sourceTopic, state, brightness, colorTemp, color, effect,
            UnmappedProperties: MapUnmapped(exposes), Transition: transition, ColorMode: colorMode);
    }

    private static DiscoveredClimateDevice MapClimate(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var currentTemp = ConsumeNumeric(exposes, LocalTemperatureKey, "Current Temperature");
        var targetTemp = ConsumeNumeric(exposes, OccupiedHeatingSetpointKey, "Target Temperature")
                         ?? ConsumeNumeric(exposes, "current_heating_setpoint", "Target Temperature");
        var mode = ConsumeEnum(exposes, "system_mode", "System Mode", Zigbee2MqttCanonicalMaps.ClimateMode);
        var runningState = ConsumeEnum(exposes, "running_state", "Running State", Zigbee2MqttCanonicalMaps.ClimateRunningState);
        var localTempCalibration = ConsumeNumeric(exposes, "local_temperature_calibration", "Local Temperature Calibration");
        var preset = ConsumeEnum(exposes, "preset", "Preset", Zigbee2MqttCanonicalMaps.ClimatePreset);
        var position = ConsumeNumeric(exposes, PositionKey, "Position");
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);
        var workdaysSchedule = ConsumeText(exposes, "workdays_schedule", "Workdays Schedule");
        var holidaysSchedule = ConsumeText(exposes, "holidays_schedule", "Holidays Schedule");
        var childLock = ConsumeEnum(exposes, "child_lock", "Child Lock", Zigbee2MqttCanonicalMaps.ChildLock);
        var awayMode = ConsumeEnum(exposes, "away_mode", "Away Mode", Zigbee2MqttCanonicalMaps.EnabledDisabled);
        var autoLock = ConsumeEnum(exposes, "auto_lock", "Auto Lock", Zigbee2MqttCanonicalMaps.EnabledDisabled);
        var windowDetection = ConsumeEnum(exposes, "window_detection", "Window Detection", Zigbee2MqttCanonicalMaps.EnabledDisabled);
        var ecoTemperature = ConsumeNumeric(exposes, "eco_temperature", "Eco Temperature");
        var comfortTemperature = ConsumeNumeric(exposes, "comfort_temperature", "Comfort Temperature");
        var awayPresetTemperature = ConsumeNumeric(exposes, "away_preset_temperature", "Away Preset Temperature");
        var boostTime = ConsumeNumeric(exposes, "boost_time", "Boost Time");
        var awayPresetDays = ConsumeNumeric(exposes, "away_preset_days", "Away Preset Days");
        var week = ConsumeEnum(exposes, "week", "Week", Zigbee2MqttCanonicalMaps.ScheduleWeek);

        DiscoveredNumericFeature? heatingSetpoint = null;
        DiscoveredNumericFeature? coolingSetpoint = null;
        if (PeekExpose(exposes, "occupied_cooling_setpoint") is { } coolingExpose)
        {
            coolingExpose.Consumed = true;
            coolingSetpoint = NumericFeatureOf(coolingExpose, "Cooling Setpoint");
            if (PeekExpose(exposes, OccupiedHeatingSetpointKey) is { } heatingExpose)
            {
                heatingSetpoint = NumericFeatureOf(heatingExpose, "Heating Setpoint");
            }
        }

        var currentHumidity = ConsumeNumeric(exposes, "current_humidity", "Current Humidity")
                              ?? ConsumeNumeric(exposes, HumidityKey, "Current Humidity");
        var targetHumidity = ConsumeNumeric(exposes, TargetHumidityKey, "Target Humidity");
        var climateFanMode = ConsumeEnum(exposes, "fan_mode", "Fan Mode", Zigbee2MqttCanonicalMaps.ClimateFanMode);
        var swingMode = ConsumeEnum(exposes, "swing_mode", "Swing Mode", Zigbee2MqttCanonicalMaps.ClimateSwingMode);
        var swingHorizontalMode = ConsumeEnum(exposes, "swing_horizontal", "Swing Horizontal Mode", Zigbee2MqttCanonicalMaps.ClimateSwingMode)
                                  ?? ConsumeEnum(exposes, "swing_horizontal_mode", "Swing Horizontal Mode", Zigbee2MqttCanonicalMaps.ClimateSwingMode);

        return new DiscoveredClimateDevice(sourceId, friendlyName, sourceTopic,
            currentTemp, targetTemp, mode, runningState, localTempCalibration,
            preset, position, batteryLow, workdaysSchedule, holidaysSchedule,
            childLock, awayMode, autoLock, windowDetection,
            ecoTemperature, comfortTemperature, awayPresetTemperature,
            boostTime, awayPresetDays, week,
            MapUnmapped(exposes),
            heatingSetpoint, coolingSetpoint,
            currentHumidity, targetHumidity,
            climateFanMode, swingMode, swingHorizontalMode);
    }

    private static DiscoveredOutletDevice MapOutlet(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var channels = ConsumeChannels(exposes);
        var power = ConsumeNumeric(exposes, PowerKey, "Power");
        var voltage = ConsumeNumeric(exposes, VoltageKey, "Voltage");
        var current = ConsumeNumeric(exposes, CurrentKey, "Current");
        var energy = ConsumeNumeric(exposes, EnergyKey, "Energy");

        var backlight = ConsumeToggle(exposes, "backlight_mode", "Backlight");
        var powerOnBehavior = ConsumePowerOnBehavior(exposes);
        var childLock = ConsumeEnum(exposes, "child_lock", "Child Lock", Zigbee2MqttCanonicalMaps.ChildLock);
        var indicatorMode = ConsumeOpenEnum(exposes, "indicator_mode", "Indicator Mode");

        return new DiscoveredOutletDevice(sourceId, friendlyName, sourceTopic, channels, power, voltage, current, energy,
            MapUnmapped(exposes), backlight, powerOnBehavior, childLock, indicatorMode);
    }

    private static DiscoveredSwitchDevice MapSwitch(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var channels = ConsumeChannels(exposes);
        var backlight = ConsumeToggle(exposes, "backlight_mode", "Backlight");
        var powerOnBehavior = ConsumePowerOnBehavior(exposes);
        var childLock = ConsumeEnum(exposes, "child_lock", "Child Lock", Zigbee2MqttCanonicalMaps.ChildLock);
        var indicatorMode = ConsumeOpenEnum(exposes, "indicator_mode", "Indicator Mode");

        return new DiscoveredSwitchDevice(sourceId, friendlyName, sourceTopic, channels, backlight, powerOnBehavior,
            MapUnmapped(exposes), childLock, indicatorMode);
    }

    private static DiscoveredSensorDevice MapSensor(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var temp = ConsumeNumeric(exposes, TemperatureKey, "Temperature");
        var humidity = ConsumeNumeric(exposes, HumidityKey, "Humidity");
        var illuminance = ConsumeNumeric(exposes, "illuminance", "Illuminance")
                          ?? ConsumeNumeric(exposes, "illuminance_lux", "Illuminance");
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);
        var batteryLevel = ConsumeBatteryLevel(exposes);
        var contactExpose = exposes.FirstOrDefault(e => e.Property == "contact" && !e.Consumed);
        if (contactExpose != null) contactExpose.Consumed = true;
        var contactOpen = contactExpose is null
            ? null
            : new DiscoveredToggleFeature("contact", contactExpose.Label ?? "Contact", false);

        var co2 = ConsumeNumeric(exposes, "co2", "CO₂");
        var voc = ConsumeNumeric(exposes, "voc", "VOC");
        var pm1 = ConsumeNumeric(exposes, "pm1", "PM1");
        var pm25 = ConsumeNumeric(exposes, "pm25", "PM2.5");
        var pm10 = ConsumeNumeric(exposes, "pm10", "PM10");
        var formaldehyde = ConsumeNumeric(exposes, "formaldehyd", "Formaldehyde")
                           ?? ConsumeNumeric(exposes, "formaldehyde", "Formaldehyde");
        var airQualityIndex = ConsumeNumeric(exposes, "aqi", "Air Quality Index")
                              ?? ConsumeNumeric(exposes, "air_quality_index", "Air Quality Index");
        var soilMoisture = ConsumeNumeric(exposes, "soil_moisture", "Soil Moisture");
        var noise = ConsumeNumeric(exposes, "noise", "Noise");
        var uvIndex = ConsumeNumeric(exposes, "uv", "UV Index")
                      ?? ConsumeNumeric(exposes, "uv_index", "UV Index");

        var power = ConsumeNumeric(exposes, PowerKey, "Power");
        var energy = ConsumeNumeric(exposes, EnergyKey, "Energy");
        var voltage = ConsumeNumeric(exposes, VoltageKey, "Voltage");
        var current = ConsumeNumeric(exposes, CurrentKey, "Current");

        var occupancyDetected = ConsumeToggle(exposes, "occupancy", "Occupancy Detected");
        var presenceDetected = ConsumeToggle(exposes, "presence", "Presence Detected");
        var motionDetected = ConsumeToggle(exposes, "motion", "Motion Detected");
        var leakDetected = ConsumeToggle(exposes, "water_leak", "Leak Detected");
        var vibrationDetected = ConsumeToggle(exposes, "vibration", "Vibration Detected");
        var tamperDetected = ConsumeToggle(exposes, "tamper", "Tamper Detected");

        return new DiscoveredSensorDevice(sourceId, friendlyName, sourceTopic, temp, humidity, illuminance,
            MotionDetected: motionDetected,
            BatteryLow: batteryLow,
            BatteryLevel: batteryLevel,
            UnmappedProperties: MapUnmapped(exposes),
            ContactOpen: contactOpen,
            Co2: co2,
            Voc: voc,
            Pm1: pm1,
            Pm25: pm25,
            Pm10: pm10,
            Formaldehyde: formaldehyde,
            AirQualityIndex: airQualityIndex,
            SoilMoisture: soilMoisture,
            Noise: noise,
            UvIndex: uvIndex,
            Power: power,
            Energy: energy,
            Voltage: voltage,
            Current: current,
            OccupancyDetected: occupancyDetected,
            PresenceDetected: presenceDetected,
            LeakDetected: leakDetected,
            VibrationDetected: vibrationDetected,
            TamperDetected: tamperDetected);
    }

    private static DiscoveredValveDevice MapValve(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var stateExpose = exposes.FirstOrDefault(e => e.Property == StateKey && !e.Consumed);
        if (stateExpose != null) stateExpose.Consumed = true;
        var isOpen = stateExpose is null
            ? new DiscoveredToggleFeature(StateKey, StateLabel, true)
            : new DiscoveredToggleFeature(stateExpose.Property!, stateExpose.Label ?? StateLabel, stateExpose.IsControllable);

        var stateEnum = ConsumeEnum(exposes, "valve_state", "Valve State", Zigbee2MqttCanonicalMaps.ValveState);

        var position = ConsumeNumeric(exposes, PositionKey, "Position");

        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);

        return new DiscoveredValveDevice(sourceId, friendlyName, sourceTopic, isOpen, stateEnum, position, batteryLow, MapUnmapped(exposes));
    }

    private static DiscoveredVacuumDevice MapVacuum(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var stateProperty = exposes.FirstOrDefault(e => e.Property == StateKey && !e.Consumed)?.Property ?? StateKey;

        var activity = ConsumeEnum(exposes, StateKey, "Activity", Zigbee2MqttCanonicalMaps.VacuumActivity);

        var command = new DiscoveredEnumFeature(stateProperty, "Command", IsControllable: true, VacuumCommandTokens.All);

        var fanSpeed = ConsumeOpenEnum(exposes, "fan_speed", "Fan Speed")
                       ?? ConsumeOpenEnum(exposes, "suction", "Fan Speed")
                       ?? ConsumeOpenEnum(exposes, "mode", "Fan Speed");

        var batteryLevel = ConsumeBatteryLevel(exposes);

        return new DiscoveredVacuumDevice(sourceId, friendlyName, sourceTopic, activity, command, fanSpeed, batteryLevel,
            MapUnmapped(exposes));
    }

    private static DiscoveredCoverDevice MapCover(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var position = ConsumeNumeric(exposes, PositionKey, "Position")!;
        var stateControl = ConsumeEnum(exposes, StateKey, StateLabel, Zigbee2MqttCanonicalMaps.CoverState);
        var moving = ConsumeToggle(exposes, "moving", "Moving");
        var tiltAngle = ConsumeNumeric(exposes, "tilt_angle", "Tilt Angle");
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);
        var tiltPercent = ConsumeNumeric(exposes, "tilt", "Tilt Percent");
        DiscoveredEnumFeature? deviceClass = null;

        return new DiscoveredCoverDevice(sourceId, friendlyName, sourceTopic, position, stateControl, moving, tiltAngle, batteryLow, MapUnmapped(exposes),
            TiltPercent: tiltPercent, DeviceClass: deviceClass);
    }

    private static DiscoveredLockDevice MapLock(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var lockState = ConsumeEnum(exposes, "lock_state", "Lock State", Zigbee2MqttCanonicalMaps.LockState)!;
        var batteryLevel = ConsumeBatteryLevel(exposes);
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);
        var doorState = ConsumeEnum(exposes, "door_state", "Door State", Zigbee2MqttCanonicalMaps.DoorState);
        var changedBy = ConsumeText(exposes, "action_user", "Changed By")
                        ?? ConsumeText(exposes, "action_source_name", "Changed By");

        return new DiscoveredLockDevice(sourceId, friendlyName, sourceTopic, lockState, batteryLevel, batteryLow, MapUnmapped(exposes),
            doorState, changedBy);
    }

    private static DiscoveredFanDevice MapFan(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var state = ConsumeToggle(exposes, StateKey, "Fan State") ?? new DiscoveredToggleFeature(StateKey, "Fan State", true);
        var fanMode = ConsumeEnum(exposes, "fan_mode", "Fan Mode", Zigbee2MqttCanonicalMaps.FanMode)!;
        var oscillation = ConsumeToggle(exposes, "oscillation", "Oscillation");
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);
        var direction = ConsumeEnum(exposes, "fan_direction", "Direction", Zigbee2MqttCanonicalMaps.FanDirection);

        return new DiscoveredFanDevice(sourceId, friendlyName, sourceTopic, state, fanMode, oscillation, batteryLow, MapUnmapped(exposes),
            Direction: direction);
    }

    private static DiscoveredSmokeCoDetectorDevice MapSmokeCoDetector(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var smoke = ConsumeToggle(exposes, "smoke", "Smoke Detected");
        var carbonMonoxide = ConsumeToggle(exposes, "carbon_monoxide", "CO Detected");
        var coPpm = ConsumeNumeric(exposes, "co", "CO PPM")
                    ?? ConsumeNumeric(exposes, "carbon_monoxide_ppm", "CO PPM");
        var testMode = ConsumeToggle(exposes, "test", "Test Mode");
        var batteryLevel = ConsumeBatteryLevel(exposes);
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);

        return new DiscoveredSmokeCoDetectorDevice(sourceId, friendlyName, sourceTopic, smoke, carbonMonoxide, coPpm, testMode, batteryLevel, batteryLow, MapUnmapped(exposes));
    }

    private static DiscoveredGasDetectorDevice MapGasDetector(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var gas = ConsumeToggle(exposes, "gas", "Gas Detected");
        var gasConcentration = ConsumeNumeric(exposes, "gas_density", "Gas Concentration")
                               ?? ConsumeNumeric(exposes, "gas_value", "Gas Concentration");
        var testMode = ConsumeToggle(exposes, "test", "Test Mode");
        var batteryLevel = ConsumeBatteryLevel(exposes);
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);

        return new DiscoveredGasDetectorDevice(sourceId, friendlyName, sourceTopic, gas, gasConcentration, testMode, batteryLevel, batteryLow, MapUnmapped(exposes));
    }

    private static DiscoveredSirenDevice MapSiren(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var warning = exposes.FirstOrDefault(e => !e.Consumed && (e.Property == WarningKey || e.Name == WarningKey));
        if (warning != null)
        {
            return MapWarningSiren(sourceId, friendlyName, sourceTopic, exposes, warning);
        }

        var alarm = ConsumeToggle(exposes, "alarm", "Alarm") ?? new DiscoveredToggleFeature("alarm", "Alarm", true);
        var tone = ConsumeSirenTone(exposes);
        var volume = ConsumeNumeric(exposes, "volume", "Volume");
        var duration = ConsumeNumeric(exposes, "duration", "Duration");

        return new DiscoveredSirenDevice(sourceId, friendlyName, sourceTopic, alarm, tone, volume, duration, MapUnmapped(exposes));
    }

    private static DiscoveredSirenDevice MapWarningSiren(
        string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes, FlatExpose warning)
    {
        var wrapperKey = warning.Property ?? warning.Name ?? WarningKey;
        warning.Consumed = true;
        var controllable = warning.IsControllable || warning.Access == 0;

        var modeExpose = exposes.FirstOrDefault(e => !e.Consumed && e.Property == "mode");
        DiscoveredEnumFeature? tone = null;
        if (modeExpose != null)
        {
            modeExpose.Consumed = true;
            var modes = (modeExpose.Values ?? [])
                .Where(v => !string.Equals(v, Zigbee2MqttSirenWarning.WarningModeStop, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            tone = new DiscoveredEnumFeature("mode", modeExpose.Label ?? "Tone", modeExpose.IsControllable, modes);
        }

        var levelExpose = exposes.FirstOrDefault(e => !e.Consumed && (e.Property == "level" || e.Property == "strobe_level"));
        DiscoveredNumericFeature? volume = null;
        if (levelExpose != null)
        {
            levelExpose.Consumed = true;
            volume = new DiscoveredNumericFeature(levelExpose.Property!, levelExpose.Label ?? "Volume",
                levelExpose.IsControllable, MinValue: 0, MaxValue: 100, Unit: "percent");
        }

        var strobe = ConsumeToggle(exposes, "strobe", "Strobe");

        var duration = ConsumeNumeric(exposes, "duration", "Duration");

        var isOn = new DiscoveredToggleFeature("mode", "Alarm", controllable);

        return new DiscoveredSirenDevice(sourceId, friendlyName, sourceTopic, isOn, tone, volume, duration,
            MapUnmapped(exposes), Strobe: strobe, WarningComposite: true, WarningWrapperKey: wrapperKey);
    }

    private static DiscoveredHumidifierDevice MapHumidifier(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var isOn = ConsumeToggle(exposes, StateKey, StateLabel) ?? new DiscoveredToggleFeature(StateKey, StateLabel, true);
        var currentHumidity = ConsumeNumeric(exposes, HumidityKey, "Current Humidity");
        var targetHumidity = ConsumeNumeric(exposes, TargetHumidityKey, "Target Humidity");
        var mode = ConsumeOpenEnum(exposes, "mode", "Mode");
        var deviceClass = ConsumeEnum(exposes, "device_class", "Device Class", Zigbee2MqttCanonicalMaps.HumidifierDeviceClass);
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);

        return new DiscoveredHumidifierDevice(sourceId, friendlyName, sourceTopic, isOn,
            currentHumidity, targetHumidity, mode, deviceClass, batteryLow, MapUnmapped(exposes));
    }

    private static DiscoveredWaterHeaterDevice MapWaterHeater(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var isOn = ConsumeToggle(exposes, StateKey, StateLabel) ?? new DiscoveredToggleFeature(StateKey, StateLabel, true);
        var currentTemperature = ConsumeNumeric(exposes, "current_temperature", "Current Temperature")
                                 ?? ConsumeNumeric(exposes, LocalTemperatureKey, "Current Temperature");
        var targetTemperature = ConsumeNumeric(exposes, TemperatureKey, "Target Temperature");
        var mode = ConsumeOpenEnum(exposes, "operation_mode", "Mode")
                   ?? ConsumeOpenEnum(exposes, "mode", "Mode");
        var awayMode = ConsumeToggle(exposes, "away_mode", "Away Mode");

        return new DiscoveredWaterHeaterDevice(sourceId, friendlyName, sourceTopic, isOn,
            currentTemperature, targetTemperature, mode, awayMode, MapUnmapped(exposes));
    }

    private static DiscoveredMediaPlayerDevice MapMediaPlayer(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var state = ConsumeEnum(exposes, "media_state", StateLabel, Zigbee2MqttCanonicalMaps.MediaPlayerState);
        var volume = ConsumeNumeric(exposes, "volume", "Volume");
        var muted = ConsumeToggle(exposes, "muted", "Muted");
        var source = ConsumeOpenEnum(exposes, "source", "Source");
        var soundMode = ConsumeOpenEnum(exposes, "sound_mode", "Sound Mode");
        var mediaTitle = ConsumeText(exposes, "media_title", "Media Title");
        var mediaArtist = ConsumeText(exposes, "media_artist", "Media Artist");
        var command = ConsumeEnum(exposes, "playback", "Command", Zigbee2MqttCanonicalMaps.MediaPlayerCommand);

        return new DiscoveredMediaPlayerDevice(sourceId, friendlyName, sourceTopic,
            state, volume, muted, source, soundMode, mediaTitle, mediaArtist, command, MapUnmapped(exposes));
    }

    private static DiscoveredAlarmControlPanelDevice MapAlarmControlPanel(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var state = ConsumeEnum(exposes, ArmModeKey, "Arm Mode", Zigbee2MqttCanonicalMaps.AlarmControlPanelState)
                    ?? new DiscoveredEnumFeature(ArmModeKey, "Arm Mode", IsControllable: true,
                        AllowedValues: AlarmControlPanelStateTokens.All);
        var batteryLow = ConsumeToggle(exposes, BatteryLowKey, BatteryLowName);

        return new DiscoveredAlarmControlPanelDevice(sourceId, friendlyName, sourceTopic, state, batteryLow, MapUnmapped(exposes));
    }

    private static DiscoveredSceneControllerDevice MapSceneController(string sourceId, string friendlyName, string sourceTopic, List<FlatExpose> exposes)
    {
        var actionExpose = exposes.FirstOrDefault(e => e.Property == "action");
        IReadOnlyList<string> availableEventTypes = [];
        if (actionExpose != null)
        {
            actionExpose.Consumed = true;
            availableEventTypes = actionExpose.Values?.ToList() ?? [];
        }

        return new DiscoveredSceneControllerDevice(
            sourceId, friendlyName, sourceTopic,
            availableEventTypes,
            MapUnmapped(exposes));
    }
}
