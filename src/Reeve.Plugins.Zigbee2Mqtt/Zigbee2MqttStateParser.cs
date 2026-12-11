using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Inbound;
using Reeve.PluginAuthoring.Units;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.Zigbee2Mqtt;

public static class Zigbee2MqttStateParser
{
    public static CanonicalDevice? Parse(
        TypedDiscoveredDevice discovered,
        Guid id,
        string sourceId,
        string friendlyName,
        string rawPayload,
        bool online,
        DateTimeOffset? lastUpdateUtc)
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

            return discovered switch
            {
                DiscoveredLightDevice light => ParseLight(light, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredSwitchDevice sw => ParseSwitch(sw, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredOutletDevice outlet => ParseOutlet(outlet, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredSensorDevice sensor => ParseSensor(sensor, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredClimateDevice climate => ParseClimate(climate, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredCoverDevice cover => ParseCover(cover, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredLockDevice lockDev => ParseLock(lockDev, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredFanDevice fan => ParseFan(fan, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredSmokeCoDetectorDevice detector => ParseSmokeCo(detector, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredGasDetectorDevice gasDetector => ParseGasDetector(gasDetector, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredValveDevice valve => ParseValve(valve, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredSirenDevice siren => ParseSiren(siren, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredHumidifierDevice humidifier => ParseHumidifier(humidifier, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredWaterHeaterDevice waterHeater => ParseWaterHeater(waterHeater, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredVacuumDevice vacuum => ParseVacuum(vacuum, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredMediaPlayerDevice media => ParseMediaPlayer(media, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredAlarmControlPanelDevice alarmPanel => ParseAlarmControlPanel(alarmPanel, id, sourceId, friendlyName, payload, online, lastUpdateUtc),
                DiscoveredSceneControllerDevice => null,
                _ => null,
            };
        }
    }

    private static LightDevice ParseLight(
        DiscoveredLightDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var builder = CanonicalDeviceBuilder.Light(id, sourceId, friendlyName).Online(online).LastUpdated(ts);

        builder.IsOn(p.GetToggle(d.State.StateKey) ?? false);

        if (d.Brightness is { } brightness && p.GetDouble(brightness.StateKey) is { } raw)
        {
            builder.WithBrightnessPercent(
                UnitConverters.VendorBrightnessToPercent(raw, UnitConverters.DefaultVendorBrightnessMax));
        }

        if (d.ColorTemperature is { } colorTemp)
        {
            var mireds = p.GetDouble(colorTemp.StateKey);
            if (mireds is > 0)
            {
                builder.WithColorTemperatureKelvin(UnitConverters.MiredsToKelvin(mireds.Value));
            }
        }

        if (ReadLightColor(d, p) is { } colorValue)
            builder.WithColor(colorValue);

        if (d.Transition is { } transition && p.GetDouble(transition.StateKey) is { } transitionVal)
        {
            builder.WithTransition(transitionVal);
        }

        if (d.ColorMode is { } colorMode && p.GetString(colorMode.StateKey) is { } colorModeVal)
        {
            builder.WithColorMode(colorModeVal);
        }

        return builder.AddUnmapped(MapUnmapped(d.UnmappedProperties, p)).Build();
    }

    private static ColorValue? ReadLightColor(DiscoveredLightDevice d, VendorPayload p)
    {
        if (d.Color is not { } color || !p.TryGet(Zigbee2MqttColor.Property(color.RedKey), out var colorState))
            return null;

        var colorProperty = Zigbee2MqttColor.Property(color.RedKey);
        byte? white = p.TryGetNestedInt(colorProperty, "white") is { } colorWhite ? ClampByte(colorWhite)
            : p.GetInt("white_brightness") is { } topLevelWhite ? ClampByte(topLevelWhite)
            : null;
        byte? warmWhite = p.TryGetNestedInt(colorProperty, "warm_white") is { } warm ? ClampByte(warm) : null;
        byte? coldWhite = p.TryGetNestedInt(colorProperty, "cold_white") is { } cold ? ClampByte(cold) : null;
        var reportedColorMode = d.ColorMode is { } mode ? p.GetString(mode.StateKey) : p.GetString("color_mode");

        return Zigbee2MqttColor.FromState(colorState, reportedColorMode, white, warmWhite, coldWhite);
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
        var childLock = d.ChildLock is { } cl ? p.GetMapped(cl.StateKey, ChildLockMap) : null;
        var indicatorMode = d.IndicatorMode is { } im ? p.GetString(im.StateKey) : null;

        return new SwitchDevice(id, sourceId, friendlyName, online, ts, channels, backlight, powerOnBehavior,
            MapUnmappedOrNull(d.UnmappedProperties, p), childLock, indicatorMode);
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

        if (d.Backlight is { } bl) builder.WithBacklight(p.GetToggle(bl.StateKey));
        if (d.PowerOnBehavior is { } pob) builder.WithPowerOnBehavior(p.GetMapped(pob.StateKey, PowerOnBehaviorMap));
        if (d.ChildLock is { } cl) builder.WithChildLock(p.GetMapped(cl.StateKey, ChildLockMap));
        if (d.IndicatorMode is { } im) builder.WithIndicatorMode(p.GetString(im.StateKey));

        return builder.AddUnmapped(MapUnmapped(d.UnmappedProperties, p)).Build();
    }

    private static SensorDevice ParseSensor(
        DiscoveredSensorDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        bool? contactOpen = d.ContactOpen is { } c
            ? p.GetToggle(c.StateKey) is { } raw ? !raw : null
            : null;

        var energy = PowerMetricConverters.EnergyToWattHours(
            ReadDoubleOrNull(p, d.Energy?.StateKey), d.Energy?.Unit);
        var voltage = PowerMetricConverters.VoltageToVolts(
            ReadDoubleOrNull(p, d.Voltage?.StateKey), d.Voltage?.Unit);
        var current = PowerMetricConverters.CurrentToAmperes(
            ReadDoubleOrNull(p, d.Current?.StateKey), d.Current?.Unit);

        return new SensorDevice(
            id, sourceId, friendlyName, online, ts,
            Temperature: ReadDoubleOrNull(p, d.Temperature?.StateKey),
            Humidity: ReadDoubleOrNull(p, d.Humidity?.StateKey),
            Illuminance: ReadDoubleOrNull(p, d.Illuminance?.StateKey),
            Pressure: null,
            MotionDetected: d.MotionDetected is { } m ? p.GetToggle(m.StateKey) : null,
            BatteryLevel: ReadBatteryLevel(p, d.BatteryLevel),
            BatteryLow: d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null,
            LinkQuality: null,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p),
            ContactOpen: contactOpen,
            Co2: ReadDoubleOrNull(p, d.Co2?.StateKey),
            Voc: ReadDoubleOrNull(p, d.Voc?.StateKey),
            Pm1: ReadDoubleOrNull(p, d.Pm1?.StateKey),
            Pm25: ReadDoubleOrNull(p, d.Pm25?.StateKey),
            Pm10: ReadDoubleOrNull(p, d.Pm10?.StateKey),
            Formaldehyde: ReadDoubleOrNull(p, d.Formaldehyde?.StateKey),
            AirQualityIndex: ReadDoubleOrNull(p, d.AirQualityIndex?.StateKey),
            SoilMoisture: ReadDoubleOrNull(p, d.SoilMoisture?.StateKey),
            Noise: ReadDoubleOrNull(p, d.Noise?.StateKey),
            UvIndex: ReadDoubleOrNull(p, d.UvIndex?.StateKey),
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

    private static ClimateDevice ParseClimate(
        DiscoveredClimateDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var builder = CanonicalDeviceBuilder.Climate(id, sourceId, friendlyName).Online(online).LastUpdated(ts);

        builder.WithCurrentTemperatureCelsius(ReadDoubleOrNull(p, d.CurrentTemperature?.StateKey));
        builder.WithTargetTemperatureCelsius(ReadDoubleOrNull(p, d.TargetTemperature?.StateKey));
        builder.WithMode(d.Mode is { } mode ? p.GetMapped(mode.StateKey, ClimateModeMap) : null);
        builder.WithRunningState(d.RunningState is { } rs ? p.GetMapped(rs.StateKey, ClimateRunningStateMap) : null);
        builder.WithLocalTemperatureCalibrationCelsius(ReadDoubleOrNull(p, d.LocalTemperatureCalibration?.StateKey));
        builder.WithPreset(d.Preset is { } preset ? p.GetMapped(preset.StateKey, ClimatePresetMap) : null);
        builder.WithPositionPercent(ReadDoubleOrNull(p, d.Position?.StateKey));
        builder.WithBatteryLow(d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null);
        builder.WithWorkdaysSchedule(d.WorkdaysSchedule is { } ws ? p.GetString(ws.StateKey) : null);
        builder.WithHolidaysSchedule(d.HolidaysSchedule is { } hs ? p.GetString(hs.StateKey) : null);
        builder.WithChildLock(d.ChildLock is { } cl ? p.GetMapped(cl.StateKey, ChildLockMap) : null);
        builder.WithAwayMode(d.AwayMode is { } am ? p.GetMapped(am.StateKey, EnabledDisabledMap) : null);
        builder.WithAutoLock(d.AutoLock is { } al ? p.GetMapped(al.StateKey, EnabledDisabledMap) : null);
        builder.WithWindowDetection(d.WindowDetection is { } wd ? p.GetMapped(wd.StateKey, EnabledDisabledMap) : null);
        builder.WithEcoTemperatureCelsius(ReadDoubleOrNull(p, d.EcoTemperature?.StateKey));
        builder.WithComfortTemperatureCelsius(ReadDoubleOrNull(p, d.ComfortTemperature?.StateKey));
        builder.WithAwayPresetTemperatureCelsius(ReadDoubleOrNull(p, d.AwayPresetTemperature?.StateKey));
        builder.WithBoostTimeMinutes(ReadDoubleOrNull(p, d.BoostTime?.StateKey));
        builder.WithAwayPresetDays(ReadDoubleOrNull(p, d.AwayPresetDays?.StateKey));
        builder.WithWeek(d.Week is { } week ? p.GetMapped(week.StateKey, ScheduleWeekMap) : null);
        builder.WithHeatingSetpointCelsius(ReadDoubleOrNull(p, d.HeatingSetpoint?.StateKey));
        builder.WithCoolingSetpointCelsius(ReadDoubleOrNull(p, d.CoolingSetpoint?.StateKey));
        builder.WithCurrentHumidityPercent(ReadDoubleOrNull(p, d.CurrentHumidity?.StateKey));
        builder.WithTargetHumidityPercent(ReadDoubleOrNull(p, d.TargetHumidity?.StateKey));
        builder.WithFanMode(d.FanMode is { } fm ? p.GetMapped(fm.StateKey, ClimateFanModeMap) : null);
        builder.WithSwingMode(d.SwingMode is { } sm ? p.GetMapped(sm.StateKey, ClimateSwingModeMap) : null);
        builder.WithSwingHorizontalMode(d.SwingHorizontalMode is { } shm ? p.GetMapped(shm.StateKey, ClimateSwingModeMap) : null);

        return builder.AddUnmapped(MapUnmapped(d.UnmappedProperties, p)).Build();
    }

    private static CoverDevice ParseCover(
        DiscoveredCoverDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var position = p.GetInt(d.Position.StateKey) ?? 0;
        var state = d.StateControl is { } sc ? p.GetMapped(sc.StateKey, CoverStateMap) : null;
        var moving = d.Moving is { } mv ? p.GetToggle(mv.StateKey) : null;
        var tilt = d.TiltAngle is { } t ? p.GetInt(t.StateKey) : null;
        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;
        var tiltPercent = d.TiltPercent is { } tp ? p.GetInt(tp.StateKey) : null;

        return new CoverDevice(id, sourceId, friendlyName, online, ts,
            UnitConverters.ClampInt(position, 0, 100), state, moving, tilt, batteryLow,
            MapUnmappedOrNull(d.UnmappedProperties, p),
            TiltPercent: tiltPercent is { } tp2 ? UnitConverters.ClampInt(tp2, 0, 100) : null);
    }

    private static LockDevice ParseLock(
        DiscoveredLockDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var raw = p.GetString(d.LockState.StateKey);
        var lockState = LockStateMap.MapOrDefault(raw, LockStateTokens.Unknown);
        var batteryLevel = ReadBatteryLevel(p, d.BatteryLevel);
        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;
        var doorState = d.DoorState is { } ds ? p.GetMapped(ds.StateKey, DoorStateMap) : null;
        var changedBy = d.ChangedBy is { } cb ? p.GetString(cb.StateKey) : null;

        return new LockDevice(id, sourceId, friendlyName, online, ts, lockState, batteryLevel, batteryLow,
            MapUnmappedOrNull(d.UnmappedProperties, p),
            doorState, changedBy);
    }

    private static FanDevice ParseFan(
        DiscoveredFanDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var isOn = p.GetToggle(d.State.StateKey) ?? false;
        var fanMode = d.FanMode is { } fm ? p.GetMapped(fm.StateKey, FanModeMap) : null;
        var oscillating = d.Oscillating is { } osc ? p.GetToggle(osc.StateKey) : null;
        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;
        var direction = d.Direction is { } dir ? p.GetMapped(dir.StateKey, FanDirectionMap) : null;

        return new FanDevice(id, sourceId, friendlyName, online, ts, isOn, fanMode, oscillating, batteryLow,
            MapUnmappedOrNull(d.UnmappedProperties, p), Direction: direction);
    }

    private static SmokeCoDetectorDevice ParseSmokeCo(
        DiscoveredSmokeCoDetectorDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var smoke = d.Smoke is { } sm ? p.GetToggle(sm.StateKey) : null;
        var co = d.CarbonMonoxide is { } c ? p.GetToggle(c.StateKey) : null;
        var coPpm = ReadDoubleOrNull(p, d.CoPpm?.StateKey);
        var testMode = d.TestMode is { } tm ? p.GetToggle(tm.StateKey) : null;
        var batteryLevel = ReadBatteryLevel(p, d.BatteryLevel);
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
        var batteryLevel = ReadBatteryLevel(p, d.BatteryLevel);
        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;

        return new GasDetectorDevice(id, sourceId, friendlyName, online, ts,
            GasDetected: gas,
            GasConcentration: gasConcentration,
            TestMode: testMode,
            BatteryLevel: batteryLevel,
            BatteryLow: batteryLow,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static ValveDevice ParseValve(
        DiscoveredValveDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var rawState = p.GetString(d.IsOpen.StateKey);
        var isOpen = rawState != null && string.Equals(rawState, "OPEN", StringComparison.OrdinalIgnoreCase);

        var state = d.State is { } st ? p.GetMapped(st.StateKey, ValveStateMap) : null;

        var position = d.Position is { } pos ? p.GetInt(pos.StateKey) : null;

        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;

        return new ValveDevice(id, sourceId, friendlyName, online, ts, isOpen, state, position, batteryLow,
            MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static SirenDevice ParseSiren(
        DiscoveredSirenDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        if (d.WarningComposite)
            return ParseWarningSiren(d, id, sourceId, friendlyName, p, online, ts);

        var isOn = p.GetToggle(d.IsOn.StateKey) ?? false;
        var tone = d.Tone is { } tone_ ? p.GetString(tone_.StateKey) : null;
        var volume = d.Volume is { } vol ? (int?)p.GetDouble(vol.StateKey) : null;
        var duration = d.Duration is { } dur ? (int?)p.GetDouble(dur.StateKey) : null;
        var strobe = d.Strobe is { } strobeF ? p.GetToggle(strobeF.StateKey) : null;

        return new SirenDevice(id, sourceId, friendlyName, online, ts, isOn, tone, volume, duration,
            MapUnmappedOrNull(d.UnmappedProperties, p), Strobe: strobe);
    }

    private static SirenDevice ParseWarningSiren(
        DiscoveredSirenDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var warningPayload = p.TryGet(d.WarningWrapperKey, out var warningEl) && warningEl.ValueKind == JsonValueKind.Object
            ? new VendorPayload(warningEl)
            : default;
        var mode = warningPayload.GetString("mode");
        var isOnW = mode != null && !string.Equals(mode, Zigbee2MqttSirenWarning.WarningModeStop, StringComparison.OrdinalIgnoreCase);
        var toneW = d.Tone is { } && mode != null
                    && !string.Equals(mode, Zigbee2MqttSirenWarning.WarningModeStop, StringComparison.OrdinalIgnoreCase)
            ? mode
            : null;
        var volumeW = d.Volume is { } volW ? Zigbee2MqttSirenWarning.WarningLevelToPercent(warningPayload.GetString(volW.StateKey)) : null;
        var strobeW = d.Strobe is { } strobeFeature ? warningPayload.GetToggle(strobeFeature.StateKey) : null;
        var durationW = d.Duration is { } durW ? (int?)warningPayload.GetDouble(durW.StateKey) : null;

        return new SirenDevice(id, sourceId, friendlyName, online, ts, isOnW, toneW, volumeW, durationW,
            MapUnmappedOrNull(d.UnmappedProperties, p), Strobe: strobeW);
    }

    private static HumidifierDevice ParseHumidifier(
        DiscoveredHumidifierDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var isOn = p.GetToggle(d.IsOn.StateKey) ?? false;
        var currentHumidity = ReadDoubleOrNull(p, d.CurrentHumidity?.StateKey);
        var targetHumidity = ReadDoubleOrNull(p, d.TargetHumidity?.StateKey);
        var mode = d.Mode is { } m ? p.GetString(m.StateKey) : null;
        var deviceClass = d.DeviceClass is { } dc ? p.GetMapped(dc.StateKey, HumidifierDeviceClassMap) : null;
        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;

        return new HumidifierDevice(id, sourceId, friendlyName, online, ts,
            isOn, currentHumidity,
            targetHumidity.HasValue ? (int)Math.Round(targetHumidity.Value, MidpointRounding.AwayFromZero) : null,
            mode, deviceClass, batteryLow,
            MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static WaterHeaterDevice ParseWaterHeater(
        DiscoveredWaterHeaterDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var isOn = p.GetToggle(d.IsOn.StateKey) ?? false;
        var currentTemperature = ReadDoubleOrNull(p, d.CurrentTemperature?.StateKey);
        var targetTemperature = ReadDoubleOrNull(p, d.TargetTemperature?.StateKey);
        var mode = d.Mode is { } m ? p.GetString(m.StateKey) : null;
        var awayMode = d.AwayMode is { } am ? p.GetToggle(am.StateKey) : null;

        return new WaterHeaterDevice(id, sourceId, friendlyName, online, ts,
            isOn, currentTemperature, targetTemperature, mode, awayMode,
            MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static VacuumDevice ParseVacuum(
        DiscoveredVacuumDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var activity = d.Activity is { } a ? p.GetMapped(a.StateKey, VacuumActivityMap) : null;
        var fanSpeed = d.FanSpeed is { } fs ? p.GetString(fs.StateKey) : null;
        var batteryLevel = ReadBatteryLevel(p, d.BatteryLevel);

        return new VacuumDevice(id, sourceId, friendlyName, online, ts,
            Activity: activity,
            Command: null,
            FanSpeed: fanSpeed,
            BatteryLevel: batteryLevel,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static MediaPlayerDevice ParseMediaPlayer(
        DiscoveredMediaPlayerDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var state = d.State is { } st ? p.GetMapped(st.StateKey, MediaPlayerStateMap) : null;
        var volume = d.Volume is { } vol ? (int?)p.GetDouble(vol.StateKey) : null;
        var muted = d.IsMuted is { } m ? p.GetToggle(m.StateKey) : null;
        var source = d.Source is { } src ? p.GetString(src.StateKey) : null;
        var soundMode = d.SoundMode is { } sm ? p.GetString(sm.StateKey) : null;
        var mediaTitle = d.MediaTitle is { } mt ? p.GetString(mt.StateKey) : null;
        var mediaArtist = d.MediaArtist is { } ma ? p.GetString(ma.StateKey) : null;

        return new MediaPlayerDevice(id, sourceId, friendlyName, online, ts,
            state, volume, muted, source, soundMode, mediaTitle, mediaArtist, Command: null,
            UnmappedProperties: MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static AlarmControlPanelDevice ParseAlarmControlPanel(
        DiscoveredAlarmControlPanelDevice d, Guid id, string sourceId, string friendlyName, VendorPayload p, bool online, DateTimeOffset? ts)
    {
        var raw = p.GetString(d.State.StateKey);
        var state = AlarmControlPanelStateMap.MapOrDefault(raw, AlarmControlPanelStateTokens.Disarmed);
        var batteryLow = d.BatteryLow is { } bl ? p.GetToggle(bl.StateKey) : null;

        return new AlarmControlPanelDevice(id, sourceId, friendlyName, online, ts, state, batteryLow,
            MapUnmappedOrNull(d.UnmappedProperties, p));
    }

    private static double? ReadDoubleOrNull(VendorPayload p, string? key) =>
        key is null ? null : p.GetDouble(key);

    private static double? ReadBatteryLevel(VendorPayload p, DiscoveredNumericFeature? feature)
    {
        if (feature is null) return null;
        if (ReadDoubleOrNull(p, feature.StateKey) is { } measured) return measured;

        var token = p.GetString(feature.StateKey);
        return token is not null && Zigbee2MqttCanonicalMaps.BatteryStatePercent.TryGetValue(token, out var percent)
            ? percent
            : null;
    }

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

    private static readonly ValueMap<string> PowerOnBehaviorMap = Zigbee2MqttCanonicalMaps.PowerOnBehavior;
    private static readonly ValueMap<string> ClimateModeMap = Zigbee2MqttCanonicalMaps.ClimateMode;
    private static readonly ValueMap<string> ClimateRunningStateMap = Zigbee2MqttCanonicalMaps.ClimateRunningState;
    private static readonly ValueMap<string> ClimatePresetMap = Zigbee2MqttCanonicalMaps.ClimatePreset;
    private static readonly ValueMap<string> ChildLockMap = Zigbee2MqttCanonicalMaps.ChildLock;
    private static readonly ValueMap<string> EnabledDisabledMap = Zigbee2MqttCanonicalMaps.EnabledDisabled;
    private static readonly ValueMap<string> ScheduleWeekMap = Zigbee2MqttCanonicalMaps.ScheduleWeek;
    private static readonly ValueMap<string> FanModeMap = Zigbee2MqttCanonicalMaps.FanMode;
    private static readonly ValueMap<string> ClimateFanModeMap = Zigbee2MqttCanonicalMaps.ClimateFanMode;
    private static readonly ValueMap<string> ClimateSwingModeMap = Zigbee2MqttCanonicalMaps.ClimateSwingMode;
    private static readonly ValueMap<string> FanDirectionMap = Zigbee2MqttCanonicalMaps.FanDirection;
    private static readonly ValueMap<string> CoverStateMap = Zigbee2MqttCanonicalMaps.CoverState;
    private static readonly ValueMap<string> LockStateMap = Zigbee2MqttCanonicalMaps.LockState;
    private static readonly ValueMap<string> DoorStateMap = Zigbee2MqttCanonicalMaps.DoorState;
    private static readonly ValueMap<string> ValveStateMap = Zigbee2MqttCanonicalMaps.ValveState;
    private static readonly ValueMap<string> HumidifierDeviceClassMap = Zigbee2MqttCanonicalMaps.HumidifierDeviceClass;
    private static readonly ValueMap<string> VacuumActivityMap = Zigbee2MqttCanonicalMaps.VacuumActivity;

    private static readonly ValueMap<string> MediaPlayerStateMap = Zigbee2MqttCanonicalMaps.MediaPlayerState;

    private static readonly ValueMap<string> AlarmControlPanelStateMap = Zigbee2MqttCanonicalMaps.AlarmControlPanelState;
}
