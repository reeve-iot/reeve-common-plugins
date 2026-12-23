using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Inbound;
using Reeve.PluginAuthoring.Units;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.HaMqttDiscovery;

public static partial class HaMqttStateParser
{
    public static CanonicalDevice? Parse(
        TypedDiscoveredDevice discovered,
        Guid id,
        string sourceId,
        string friendlyName,
        string rawPayload,
        bool online,
        DateTimeOffset? lastUpdateUtc,
        IReadOnlySet<string>? reportedStateKeys = null)
    {
        ArgumentNullException.ThrowIfNull(discovered);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawPayload);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var payload = new VendorPayload(document.RootElement);

            CanonicalDevice? canonical = discovered switch
            {
                DiscoveredSensorDevice sensor => ParseSensor(sensor, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredSwitchDevice sw => ParseSwitch(sw, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredOutletDevice outlet => ParseOutlet(outlet, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredSmokeCoDetectorDevice detector => ParseSmokeCo(detector, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredGasDetectorDevice gasDetector => ParseGasDetector(gasDetector, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredLightDevice light => ParseLight(light, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredLockDevice lockDev => ParseLock(lockDev, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredCoverDevice cover => ParseCover(cover, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredClimateDevice climate => ParseClimate(climate, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredFanDevice fan => ParseFan(fan, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredValveDevice valve => ParseValve(valve, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredHumidifierDevice humidifier => ParseHumidifier(humidifier, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredWaterHeaterDevice heater => ParseWaterHeater(heater, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredVacuumDevice vacuum => ParseVacuum(vacuum, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredAlarmControlPanelDevice panel => ParseAlarmPanel(panel, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                _ => null,
            };

            if (canonical is null || reportedStateKeys is null)
            {
                return canonical;
            }

            return canonical with { ReportedKeys = HaReportedKeys.For(discovered, reportedStateKeys) };
        }
    }

    private static SensorDevice ParseSensor(
        DiscoveredSensorDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var energy = PowerMetricConverters.EnergyToWattHours(ReadDoubleOrNull(p, d.Energy?.StateKey), d.Energy?.Unit);
        var voltage = PowerMetricConverters.VoltageToVolts(ReadDoubleOrNull(p, d.Voltage?.StateKey), d.Voltage?.Unit);
        var current = PowerMetricConverters.CurrentToAmperes(ReadDoubleOrNull(p, d.Current?.StateKey), d.Current?.Unit);

        return new SensorDevice(
            id, sourceId, friendlyName, online, ts,
            Temperature: HaTemperature.ToCelsius(ReadDoubleOrNull(p, d.Temperature?.StateKey), d.Temperature?.Unit),
            Humidity: ReadDoubleOrNull(p, d.Humidity?.StateKey),
            Illuminance: ReadDoubleOrNull(p, d.Illuminance?.StateKey),
            Pressure: null,
            MotionDetected: d.MotionDetected is { } m ? p.GetToggle(m.StateKey) : null,
            BatteryLevel: ReadDoubleOrNull(p, d.BatteryLevel?.StateKey),
            BatteryLow: d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null,
            LinkQuality: null,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p),
            ContactOpen: d.ContactOpen is { } co ? p.GetToggle(co.StateKey) : null,
            Co2: ReadDoubleOrNull(p, d.Co2?.StateKey),
            Voc: ReadDoubleOrNull(p, d.Voc?.StateKey),
            Pm1: ReadDoubleOrNull(p, d.Pm1?.StateKey),
            Pm25: ReadDoubleOrNull(p, d.Pm25?.StateKey),
            Pm10: ReadDoubleOrNull(p, d.Pm10?.StateKey),
            Formaldehyde: null,
            AirQualityIndex: ReadDoubleOrNull(p, d.AirQualityIndex?.StateKey),
            SoilMoisture: null,
            Noise: ReadDoubleOrNull(p, d.Noise?.StateKey),
            UvIndex: null,
            Power: ReadDoubleOrNull(p, d.Power?.StateKey),
            Energy: energy,
            Voltage: voltage,
            Current: current,
            OccupancyDetected: d.OccupancyDetected is { } occ ? p.GetToggle(occ.StateKey) : null,
            PresenceDetected: d.PresenceDetected is { } pres ? p.GetToggle(pres.StateKey) : null,
            LeakDetected: d.LeakDetected is { } leak ? p.GetToggle(leak.StateKey) : null,
            VibrationDetected: d.VibrationDetected is { } vib ? p.GetToggle(vib.StateKey) : null,
            TamperDetected: d.TamperDetected is { } tamp ? p.GetToggle(tamp.StateKey) : null,
            GasDetected: d.GasDetected is { } gas ? p.GetToggle(gas.StateKey) : null);
    }

    private static SwitchDevice ParseSwitch(
        DiscoveredSwitchDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var channels = d.Channels
            .Select(c => new SwitchChannel(c.Index, p.GetToggle(c.StateKey) ?? false, c.Name))
            .ToList();

        var backlight = d.Backlight is { } bl ? p.GetToggle(bl.StateKey) : null;
        var powerOnBehavior = d.PowerOnBehavior is { } pob
            ? p.GetMapped(pob.StateKey, PowerOnBehaviorMap)
            : null;

        return new SwitchDevice(id, sourceId, friendlyName, online, ts, channels, backlight, powerOnBehavior,
            MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static OutletDevice ParseOutlet(
        DiscoveredOutletDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var builder = CanonicalDeviceBuilder.Outlet(id, sourceId, friendlyName).Online(online).LastUpdated(ts);

        foreach (var c in d.Channels)
        {
            builder.AddChannel(c.Index, p.GetToggle(c.StateKey) ?? false, label: c.Name);
        }

        var power = PowerMetricConverters.PowerToWatts(ReadDoubleOrNull(p, d.PowerWatts?.StateKey), d.PowerWatts?.Unit);
        var energy = PowerMetricConverters.EnergyToWattHours(ReadDoubleOrNull(p, d.EnergyKWh?.StateKey), d.EnergyKWh?.Unit);
        var voltage = PowerMetricConverters.VoltageToVolts(ReadDoubleOrNull(p, d.VoltageVolts?.StateKey), d.VoltageVolts?.Unit);
        var current = PowerMetricConverters.CurrentToAmperes(ReadDoubleOrNull(p, d.CurrentAmperes?.StateKey), d.CurrentAmperes?.Unit);

        if (power.HasValue || energy.HasValue || voltage.HasValue || current.HasValue)
        {
            builder.WithPower(power, energy, voltage, current);
        }

        return builder.AddUnmapped(MapUnmapped(d.UnmappedProperties, p)).Build();
    }

    private static SmokeCoDetectorDevice ParseSmokeCo(
        DiscoveredSmokeCoDetectorDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var smoke = d.Smoke is { } sm ? p.GetToggle(sm.StateKey) : null;
        var co = d.CarbonMonoxide is { } c ? p.GetToggle(c.StateKey) : null;
        var coPpm = ReadDoubleOrNull(p, d.CoPpm?.StateKey);
        var testMode = d.TestMode is { } tm ? p.GetToggle(tm.StateKey) : null;
        var batteryLevel = ReadDoubleOrNull(p, d.BatteryLevel?.StateKey);
        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;

        return new SmokeCoDetectorDevice(id, sourceId, friendlyName, online, ts,
            SmokeDetected: smoke,
            CoDetected: co,
            CoPpm: coPpm,
            TestMode: testMode,
            BatteryLevel: batteryLevel,
            BatteryLow: batteryLow,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static GasDetectorDevice ParseGasDetector(
        DiscoveredGasDetectorDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var gas = d.GasDetected is { } g ? p.GetToggle(g.StateKey) : null;
        var gasConcentration = ReadDoubleOrNull(p, d.GasConcentration?.StateKey);
        var testMode = d.TestMode is { } tm ? p.GetToggle(tm.StateKey) : null;
        var batteryLevel = ReadDoubleOrNull(p, d.BatteryLevel?.StateKey);
        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;

        return new GasDetectorDevice(id, sourceId, friendlyName, online, ts,
            GasDetected: gas,
            GasConcentration: gasConcentration,
            TestMode: testMode,
            BatteryLevel: batteryLevel,
            BatteryLow: batteryLow,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static LightDevice ParseLight(
        DiscoveredLightDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var builder = CanonicalDeviceBuilder.Light(id, sourceId, friendlyName).Online(online).LastUpdated(ts);

        builder.IsOn(p.GetToggle(d.State.StateKey) ?? false);

        if (d.Brightness is { } brightness && p.GetDouble(brightness.StateKey) is { } raw)
        {
            var vendorMax = (int)(brightness.MaxValue ?? UnitConverters.DefaultVendorBrightnessMax);
            if (vendorMax <= 0) vendorMax = UnitConverters.DefaultVendorBrightnessMax;
            builder.WithBrightnessPercent(UnitConverters.VendorBrightnessToPercent(raw, vendorMax));
        }

        if (d.ColorTemperature is { } colorTemp)
        {
            var mireds = p.GetDouble(colorTemp.StateKey);
            if (mireds is > 0)
            {
                builder.WithColorTemperatureKelvin(UnitConverters.MiredsToKelvin(mireds.Value));
            }
        }

        if (d.Color is { } color)
        {
            var r = p.GetInt(color.RedKey);
            var g = p.GetInt(color.GreenKey);
            var b = p.GetInt(color.BlueKey);
            if (r.HasValue && g.HasValue && b.HasValue)
            {
                builder.WithColor(new ColorValue(ClampByte(r.Value), ClampByte(g.Value), ClampByte(b.Value)));
            }
        }

        if (d.Effect is { } effectFeature && p.GetString(effectFeature.StateKey) is { } effectName)
        {
            builder.WithEffect(effectName);
        }

        return builder.AddUnmapped(MapUnmapped(d.UnmappedProperties, p)).Build();
    }

    private static LockDevice ParseLock(
        DiscoveredLockDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var lockMap = HaMqttCanonicalMaps.BuildLockStateMap(d.LockState.AllowedValues);
        var raw = p.GetString(d.LockState.StateKey);
        var lockState = lockMap.MapOrDefault(raw, LockStateTokens.Unknown);
        var batteryLevel = ReadDoubleOrNull(p, d.BatteryLevel?.StateKey);
        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;

        return new LockDevice(id, sourceId, friendlyName, online, ts, lockState, batteryLevel, batteryLow,
            MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static CoverDevice ParseCover(
        DiscoveredCoverDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        string? state = null;
        if (d.StateControl is { } sc)
        {
            var coverMap = HaMqttCanonicalMaps.BuildCoverStateMap(sc.AllowedValues);
            state = p.GetMapped(sc.StateKey, coverMap);
        }

        var position = (int?)p.GetDouble(d.Position.StateKey);

        return new CoverDevice(id, sourceId, friendlyName, online, ts, position, state,
            Moving: null,
            TiltAngle: null,
            BatteryLow: d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static ClimateDevice ParseClimate(
        DiscoveredClimateDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var builder = CanonicalDeviceBuilder.Climate(id, sourceId, friendlyName).Online(online).LastUpdated(ts);

        if (d.Mode is { } mode)
        {
            builder.WithMode(p.GetMapped(mode.StateKey, ClimateModeMap));
        }

        if (d.CurrentTemperature is { } current)
        {
            builder.WithCurrentTemperatureCelsius(HaTemperature.ToCelsius(p.GetDouble(current.StateKey), current.Unit));
        }
        if (d.TargetTemperature is { } target)
        {
            builder.WithTargetTemperatureCelsius(HaTemperature.ToCelsius(p.GetDouble(target.StateKey), target.Unit));
        }

        if (d.BatteryLow is { } bl)
        {
            builder.WithBatteryLow(p.GetToggle(bl.StateKey));
        }

        return builder.AddUnmapped(MapUnmapped(d.UnmappedProperties, p)).Build() with
        {
            HeatingSetpoint = HaTemperature.ToCelsius(ReadDoubleOrNull(p, d.HeatingSetpoint?.StateKey), d.HeatingSetpoint?.Unit),
            CoolingSetpoint = HaTemperature.ToCelsius(ReadDoubleOrNull(p, d.CoolingSetpoint?.StateKey), d.CoolingSetpoint?.Unit),
        };
    }

    private static FanDevice ParseFan(
        DiscoveredFanDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var isOn = p.GetToggle(d.State.StateKey) ?? false;
        var oscillating = d.Oscillating is { } osc ? p.GetToggle(osc.StateKey) : null;
        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;
        var presetMode = d.PresetMode is { } pm ? p.GetString(pm.StateKey) : null;

        return new FanDevice(id, sourceId, friendlyName, online, ts, isOn,
            FanMode: null,
            oscillating, batteryLow,
            MapUnmappedOrNull(d.UnmappedProperties, p),
            Percent: ReadIntOrNull(p, d.SpeedPercent?.StateKey),
            PresetMode: presetMode);
    }

    private static double? ReadDoubleOrNull(VendorPayload p, string? key) =>
        key is null ? null : p.GetDouble(key);

    private static byte ClampByte(int value) => (byte)Math.Clamp(value, 0, 255);

    private static IReadOnlyList<CanonicalUnmappedProperty> MapUnmapped(
        IReadOnlyCollection<DiscoveredUnmappedProperty>? properties, VendorPayload p) =>
        MapUnmappedOrNull(properties, p) ?? [];

    private static IReadOnlyList<CanonicalUnmappedProperty>? MapUnmappedOrNull(
        IReadOnlyCollection<DiscoveredUnmappedProperty>? properties, VendorPayload p)
    {
        if (properties is null || properties.Count == 0)
        {
            return null;
        }

        var result = new List<CanonicalUnmappedProperty>(properties.Count);
        foreach (var prop in properties)
        {
            if (!Enum.TryParse<UnmappedPropertyValueType>(prop.ValueType, ignoreCase: true, out var valueType))
            {
                valueType = UnmappedPropertyValueType.String;
            }

            result.Add(new CanonicalUnmappedProperty(
                prop.Key,
                valueType,
                p.GetString(prop.Key) ?? prop.CurrentValue,
                prop.DisplayName,
                prop.AllowedValues?.ToArray(),
                prop.IsControllable,
                prop.Unit,
                prop.Description));
        }

        return result;
    }

    private static readonly ValueMap<string> PowerOnBehaviorMap = HaMqttCanonicalMaps.PowerOnBehavior;
    private static readonly ValueMap<string> ClimateModeMap = HaMqttCanonicalMaps.ClimateMode;
}
