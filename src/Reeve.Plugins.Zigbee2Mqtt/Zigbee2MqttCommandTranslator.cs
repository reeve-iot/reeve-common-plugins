using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Commands;
using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.Zigbee2Mqtt;

public static class Zigbee2MqttCommandTranslator
{

    private const string LightIsOnKey = "light.isOn";
    private const string LightBrightnessKey = "light.brightness";
    private const string LightColorTemperatureKey = "light.colorTemperature";
    private const string LightColorKey = "light.color";
    private const string LightEffectKey = "light.effect";
    private const string LightTransitionKey = "light.transition";

    private const string SwitchBacklightKey = "switch.backlight";
    private const string SwitchPowerOnBehaviorKey = "switch.powerOnBehavior";
    private const string SwitchChildLockKey = "switch.childLock";
    private const string SwitchIndicatorModeKey = "switch.indicatorMode";

    private const string OutletBacklightKey = "outlet.backlight";
    private const string OutletPowerOnBehaviorKey = "outlet.powerOnBehavior";
    private const string OutletChildLockKey = "outlet.childLock";
    private const string OutletIndicatorModeKey = "outlet.indicatorMode";

    private const string ClimateModeKey = "climate.mode";
    private const string ClimateTargetTemperatureKey = "climate.targetTemperature";
    private const string ClimateHeatingSetpointKey = "climate.heatingSetpoint";
    private const string ClimateCoolingSetpointKey = "climate.coolingSetpoint";
    private const string ClimatePresetKey = "climate.preset";
    private const string ClimateChildLockKey = "climate.childLock";
    private const string ClimateAwayModeKey = "climate.awayMode";
    private const string ClimateAutoLockKey = "climate.autoLock";
    private const string ClimateWindowDetectionKey = "climate.windowDetection";
    private const string ClimateWeekKey = "climate.week";
    private const string ClimateLocalTemperatureCalibrationKey = "climate.localTemperatureCalibration";
    private const string ClimateEcoTemperatureKey = "climate.ecoTemperature";
    private const string ClimateComfortTemperatureKey = "climate.comfortTemperature";
    private const string ClimateAwayPresetTemperatureKey = "climate.awayPresetTemperature";
    private const string ClimateBoostTimeKey = "climate.boostTime";
    private const string ClimateAwayPresetDaysKey = "climate.awayPresetDays";
    private const string ClimateWorkdaysScheduleKey = "climate.workdaysSchedule";
    private const string ClimateHolidaysScheduleKey = "climate.holidaysSchedule";
    private const string ClimateTargetHumidityKey = "climate.targetHumidity";
    private const string ClimateFanModeKey = "climate.fanMode";
    private const string ClimateSwingModeKey = "climate.swingMode";
    private const string ClimateSwingHorizontalModeKey = "climate.swingHorizontalMode";

    private const string CoverStateKey = "cover.state";
    private const string CoverPositionKey = "cover.position";
    private const string CoverTiltPercentKey = "cover.tiltPercent";

    private const string LockStateKey = "lock.lockState";

    private const string FanIsOnKey = "fan.isOn";
    private const string FanModeKey = "fan.fanMode";
    private const string FanOscillatingKey = "fan.oscillating";
    private const string FanDirectionKey = "fan.direction";

    private const string ValveIsOpenKey = "valve.isOpen";
    private const string ValvePositionKey = "valve.position";

    private const string SirenIsOnKey = "siren.isOn";
    private const string SirenToneKey = "siren.tone";
    private const string SirenVolumeKey = "siren.volume";
    private const string SirenDurationKey = "siren.duration";
    private const string SirenStrobeKey = "siren.strobe";
    private const string HumidifierIsOnKey = "humidifier.isOn";
    private const string HumidifierTargetHumidityKey = "humidifier.targetHumidity";
    private const string HumidifierModeKey = "humidifier.mode";
    private const string MediaPlayerCommandKey = "mediaplayer.command";
    private const string MediaPlayerVolumeKey = "mediaplayer.volume";
    private const string MediaPlayerIsMutedKey = "mediaplayer.isMuted";
    private const string MediaPlayerSourceKey = "mediaplayer.source";
    private const string MediaPlayerSoundModeKey = "mediaplayer.soundMode";

    private const string WaterHeaterIsOnKey = "waterheater.isOn";
    private const string WaterHeaterTargetTemperatureKey = "waterheater.targetTemperature";
    private const string WaterHeaterModeKey = "waterheater.mode";
    private const string WaterHeaterAwayModeKey = "waterheater.awayMode";
    private const string VacuumCommandKey = "vacuum.command";
    private const string VacuumFanSpeedKey = "vacuum.fanSpeed";

    private const string AlarmControlPanelStateKey = "alarmcontrolpanel.state";

    public static IReadOnlyDictionary<string, object?> Translate(DeviceCommand command, TypedDiscoveredDevice discovered)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(discovered);

        var reader = new DeviceCommandReader(command);
        var wire = new Dictionary<string, object?>(StringComparer.Ordinal);

        switch (command.DeviceType)
        {
            case DeviceType.Light when discovered is DiscoveredLightDevice light:
                TranslateLight(reader, light, wire);
                break;
            case DeviceType.Switch when discovered is DiscoveredSwitchDevice sw:
                TranslateSwitch(reader, sw, wire);
                break;
            case DeviceType.Outlet when discovered is DiscoveredOutletDevice outlet:
                TranslateOutlet(reader, outlet, wire);
                break;
            case DeviceType.Climate when discovered is DiscoveredClimateDevice climate:
                TranslateClimate(reader, climate, wire);
                break;
            case DeviceType.Cover when discovered is DiscoveredCoverDevice cover:
                TranslateCover(reader, cover, wire);
                break;
            case DeviceType.Lock when discovered is DiscoveredLockDevice lockDev:
                TranslateLock(reader, lockDev, wire);
                break;
            case DeviceType.Fan when discovered is DiscoveredFanDevice fan:
                TranslateFan(reader, fan, wire);
                break;
            case DeviceType.Valve when discovered is DiscoveredValveDevice valve:
                TranslateValve(reader, valve, wire);
                break;
            case DeviceType.Siren when discovered is DiscoveredSirenDevice siren:
                TranslateSiren(reader, siren, wire);
                break;
            case DeviceType.Humidifier when discovered is DiscoveredHumidifierDevice humidifier:
                TranslateHumidifier(reader, humidifier, wire);
                break;
            case DeviceType.WaterHeater when discovered is DiscoveredWaterHeaterDevice waterHeater:
                TranslateWaterHeater(reader, waterHeater, wire);
                break;
            case DeviceType.Vacuum when discovered is DiscoveredVacuumDevice vacuum:
                TranslateVacuum(reader, vacuum, wire);
                break;
            case DeviceType.MediaPlayer when discovered is DiscoveredMediaPlayerDevice media:
                TranslateMediaPlayer(reader, media, wire);
                break;
            case DeviceType.AlarmControlPanel when discovered is DiscoveredAlarmControlPanelDevice alarmPanel:
                TranslateAlarmControlPanel(reader, alarmPanel, wire);
                break;

            default:
                break;
        }

        if (wire.Count == 0)
            throw new NotSupportedException(
                $"The {command.DeviceType} command resolves to nothing Zigbee2MQTT device '{discovered.SourceId}' can do, so nothing was published.");
        return wire;
    }

    private static void TranslateLight(DeviceCommandReader reader, DiscoveredLightDevice d, Dictionary<string, object?> wire)
    {
        if (reader.GetToggleWire(LightIsOnKey, OnOffWireMap) is { } isOn)
        {
            wire[d.State.StateKey] = isOn;
        }

        if (d.Brightness is { } brightness &&
            reader.GetNumberWire(
                LightBrightnessKey,
                p => UnitConverters.PercentToVendorBrightness(p, UnitConverters.DefaultVendorBrightnessMax)) is { } value)
        {
            wire[brightness.StateKey] = value;
        }

        if (d.ColorTemperature is { } colorTemp &&
            reader.GetNumberWire(LightColorTemperatureKey, UnitConverters.KelvinToMireds) is { } mireds)
        {
            wire[colorTemp.StateKey] = mireds;
        }

        if (d.Color is { } color && reader.GetColor(LightColorKey) is { } rgb)
        {
            var colorObj = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["r"] = (int)rgb.Red,
                ["g"] = (int)rgb.Green,
                ["b"] = (int)rgb.Blue,
            };
            if (rgb.White.HasValue)
            {
                colorObj["white"] = (int)rgb.White.Value;
            }
            if (rgb.WarmWhite.HasValue)
            {
                colorObj["warm_white"] = (int)rgb.WarmWhite.Value;
            }
            if (rgb.ColdWhite.HasValue)
            {
                colorObj["cold_white"] = (int)rgb.ColdWhite.Value;
            }

            wire[Zigbee2MqttColor.Property(color.RedKey)] = colorObj;
        }

        if (d.Effect is { } effect && reader.GetText(LightEffectKey) is { } effectName)
        {
            wire[effect.StateKey] = effectName;
        }

        if (d.Transition is { } transition && reader.GetNumber(LightTransitionKey) is { } transitionSeconds)
        {
            wire[transition.StateKey] = transitionSeconds;
        }
    }

    private static void TranslateSwitch(DeviceCommandReader reader, DiscoveredSwitchDevice d, Dictionary<string, object?> wire)
    {
        TranslateChannelToggles(reader, "switch", d.Channels, wire);

        if (d.Backlight is { } backlight && reader.GetToggleWire(SwitchBacklightKey, OnOffWireMap) is { } bl)
        {
            wire[backlight.StateKey] = bl;
        }

        if (d.PowerOnBehavior is { } pob && reader.GetTokenWire(SwitchPowerOnBehaviorKey, PowerOnBehaviorWireMap) is { } value)
        {
            wire[pob.StateKey] = value;
        }

        if (d.ChildLock is { } childLock && reader.GetTokenWire(SwitchChildLockKey, ChildLockWireMap) is { } childLockValue)
        {
            wire[childLock.StateKey] = childLockValue;
        }

        if (d.IndicatorMode is { } indicatorMode && reader.GetOpenEnumText(SwitchIndicatorModeKey) is { } indicatorValue)
        {
            wire[indicatorMode.StateKey] = indicatorValue;
        }
    }

    private static void TranslateOutlet(DeviceCommandReader reader, DiscoveredOutletDevice d, Dictionary<string, object?> wire)
    {
        TranslateChannelToggles(reader, "outlet", d.Channels, wire);

        if (d.Backlight is { } backlight && reader.GetToggleWire(OutletBacklightKey, OnOffWireMap) is { } bl)
        {
            wire[backlight.StateKey] = bl;
        }

        if (d.PowerOnBehavior is { } pob && reader.GetTokenWire(OutletPowerOnBehaviorKey, PowerOnBehaviorWireMap) is { } value)
        {
            wire[pob.StateKey] = value;
        }

        if (d.ChildLock is { } childLock && reader.GetTokenWire(OutletChildLockKey, ChildLockWireMap) is { } childLockValue)
        {
            wire[childLock.StateKey] = childLockValue;
        }

        if (d.IndicatorMode is { } indicatorMode && reader.GetOpenEnumText(OutletIndicatorModeKey) is { } indicatorValue)
        {
            wire[indicatorMode.StateKey] = indicatorValue;
        }
    }

    private static void TranslateClimate(DeviceCommandReader reader, DiscoveredClimateDevice d, Dictionary<string, object?> wire)
    {
        if (d.Mode is { } mode && reader.GetTokenWire(ClimateModeKey, ClimateModeWireMap) is { } value)
        {
            wire[mode.StateKey] = value;
        }

        if (d.TargetTemperature is { } target && reader.GetNumber(ClimateTargetTemperatureKey) is { } targetValue)
        {
            wire[target.StateKey] = targetValue;
        }

        if (d.HeatingSetpoint is { } heating && reader.GetNumber(ClimateHeatingSetpointKey) is { } heatingValue)
        {
            wire[heating.StateKey] = heatingValue;
        }

        if (d.CoolingSetpoint is { } cooling && reader.GetNumber(ClimateCoolingSetpointKey) is { } coolingValue)
        {
            wire[cooling.StateKey] = coolingValue;
        }

        if (d.Preset is { } preset && reader.GetTokenWire(ClimatePresetKey, ClimatePresetWireMap) is { } presetValue)
        {
            wire[preset.StateKey] = presetValue;
        }

        if (d.ChildLock is { } childLock && reader.GetTokenWire(ClimateChildLockKey, ChildLockWireMap) is { } childLockValue)
        {
            wire[childLock.StateKey] = childLockValue;
        }

        if (d.AwayMode is { } awayMode && reader.GetTokenWire(ClimateAwayModeKey, EnabledDisabledWireMap) is { } awayValue)
        {
            wire[awayMode.StateKey] = awayValue;
        }

        if (d.AutoLock is { } autoLock && reader.GetTokenWire(ClimateAutoLockKey, EnabledDisabledWireMap) is { } autoLockValue)
        {
            wire[autoLock.StateKey] = autoLockValue;
        }

        if (d.WindowDetection is { } windowDetection && reader.GetTokenWire(ClimateWindowDetectionKey, EnabledDisabledWireMap) is { } windowValue)
        {
            wire[windowDetection.StateKey] = windowValue;
        }

        if (d.Week is { } week && reader.GetTokenWire(ClimateWeekKey, ScheduleWeekWireMap) is { } weekValue)
        {
            wire[week.StateKey] = weekValue;
        }

        AddNumberIfPresent(reader, ClimateLocalTemperatureCalibrationKey, d.LocalTemperatureCalibration, wire);
        AddNumberIfPresent(reader, ClimateEcoTemperatureKey, d.EcoTemperature, wire);
        AddNumberIfPresent(reader, ClimateComfortTemperatureKey, d.ComfortTemperature, wire);
        AddNumberIfPresent(reader, ClimateAwayPresetTemperatureKey, d.AwayPresetTemperature, wire);
        AddNumberIfPresent(reader, ClimateBoostTimeKey, d.BoostTime, wire);
        AddNumberIfPresent(reader, ClimateAwayPresetDaysKey, d.AwayPresetDays, wire);

        if (d.WorkdaysSchedule is { } workdays && reader.GetText(ClimateWorkdaysScheduleKey) is { } workdaysValue)
        {
            wire[workdays.StateKey] = workdaysValue;
        }

        if (d.HolidaysSchedule is { } holidays && reader.GetText(ClimateHolidaysScheduleKey) is { } holidaysValue)
        {
            wire[holidays.StateKey] = holidaysValue;
        }

        AddNumberIfPresent(reader, ClimateTargetHumidityKey, d.TargetHumidity, wire);

        if (d.FanMode is { } climateFanMode && reader.GetTokenWire(ClimateFanModeKey, ClimateFanModeWireMap) is { } fanModeValue)
        {
            wire[climateFanMode.StateKey] = fanModeValue;
        }

        if (d.SwingMode is { } swingMode && reader.GetTokenWire(ClimateSwingModeKey, ClimateSwingModeWireMap) is { } swingValue)
        {
            wire[swingMode.StateKey] = swingValue;
        }

        if (d.SwingHorizontalMode is { } swingH && reader.GetTokenWire(ClimateSwingHorizontalModeKey, ClimateSwingModeWireMap) is { } swingHValue)
        {
            wire[swingH.StateKey] = swingHValue;
        }
    }

    private static void TranslateCover(DeviceCommandReader reader, DiscoveredCoverDevice d, Dictionary<string, object?> wire)
    {
        if (d.StateControl is { } stateControl && reader.GetTokenWire(CoverStateKey, CoverStateWireMap) is { } state)
        {
            wire[stateControl.StateKey] = state;
        }

        if (reader.GetNumber(CoverPositionKey) is { } position)
        {
            wire[d.Position.StateKey] = UnitConverters.ClampInt((int)Math.Round(position, MidpointRounding.AwayFromZero), 0, 100);
        }

        if (d.TiltPercent is { } tiltPercent && reader.GetNumber(CoverTiltPercentKey) is { } tiltValue)
        {
            wire[tiltPercent.StateKey] = UnitConverters.ClampInt((int)Math.Round(tiltValue, MidpointRounding.AwayFromZero), 0, 100);
        }
    }

    private static void TranslateLock(DeviceCommandReader reader, DiscoveredLockDevice d, Dictionary<string, object?> wire)
    {
        if (reader.GetTokenWire(LockStateKey, LockStateWireMap) is { } lockState)
        {
            wire[d.LockState.StateKey] = lockState;
        }
    }

    private static void TranslateFan(DeviceCommandReader reader, DiscoveredFanDevice d, Dictionary<string, object?> wire)
    {
        if (reader.GetToggleWire(FanIsOnKey, OnOffWireMap) is { } isOn)
        {
            wire[d.State.StateKey] = isOn;
        }

        if (d.FanMode is { } fanModeFeature && reader.GetTokenWire(FanModeKey, FanModeWireMap) is { } fanMode)
        {
            wire[fanModeFeature.StateKey] = fanMode;
        }

        if (d.Oscillating is { } oscillating && reader.GetToggleWire(FanOscillatingKey, OnOffWireMap) is { } osc)
        {
            wire[oscillating.StateKey] = osc;
        }

        if (d.Direction is { } direction && reader.GetTokenWire(FanDirectionKey, FanDirectionWireMap) is { } dir)
        {
            wire[direction.StateKey] = dir;
        }
    }

    private static void TranslateValve(DeviceCommandReader reader, DiscoveredValveDevice d, Dictionary<string, object?> wire)
    {
        if (reader.GetToggleWire(ValveIsOpenKey, ValveIsOpenWireMap) is { } isOpen)
        {
            wire[d.IsOpen.StateKey] = isOpen;
        }

        if (d.Position is { } pos && reader.GetNumber(ValvePositionKey) is { } posValue)
        {
            wire[pos.StateKey] = UnitConverters.ClampInt((int)Math.Round(posValue, MidpointRounding.AwayFromZero), 0, 100);
        }
    }

    private const string WarningModeDefaultOn = "burglar";

    private static void TranslateSiren(DeviceCommandReader reader, DiscoveredSirenDevice d, Dictionary<string, object?> wire)
    {
        if (d.WarningComposite)
        {
            TranslateWarningSiren(reader, d, wire);
            return;
        }

        if (reader.GetToggleWire(SirenIsOnKey, OnOffWireMap) is { } isOn)
        {
            wire[d.IsOn.StateKey] = isOn;
        }

        if (d.Tone is { } toneFeature && reader.GetOpenEnumText(SirenToneKey) is { } tone)
        {
            wire[toneFeature.StateKey] = tone;
        }

        if (d.Volume is { } volumeFeature && reader.GetNumber(SirenVolumeKey) is { } volume)
        {
            wire[volumeFeature.StateKey] = volume;
        }

        if (d.Duration is { } durationFeature && reader.GetNumber(SirenDurationKey) is { } duration)
        {
            wire[durationFeature.StateKey] = duration;
        }

        if (d.Strobe is { } strobeFeature && reader.GetToggleWire(SirenStrobeKey, OnOffWireMap) is { } strobe)
        {
            wire[strobeFeature.StateKey] = strobe;
        }
    }

    private static void TranslateWarningSiren(DeviceCommandReader reader, DiscoveredSirenDevice d, Dictionary<string, object?> wire)
    {
        var isOn = reader.GetToggle(SirenIsOnKey);
        var tone = d.Tone is { } ? reader.GetOpenEnumText(SirenToneKey) : null;
        var volume = d.Volume is { } ? reader.GetNumber(SirenVolumeKey) : null;
        var strobe = d.Strobe is { } ? reader.GetToggle(SirenStrobeKey) : null;
        var duration = d.Duration is { } ? reader.GetNumber(SirenDurationKey) : null;

        var warning = new Dictionary<string, object?>(StringComparer.Ordinal);

        if (isOn == false)
        {
            warning["mode"] = Zigbee2MqttSirenWarning.WarningModeStop;
        }
        else if (isOn == true)
        {
            warning["mode"] = tone ?? WarningModeDefaultOn;
        }
        else if (tone is not null)
        {
            warning["mode"] = tone;
        }

        if (volume is { } vol && d.Volume is { } volumeFeature)
        {
            warning[volumeFeature.StateKey] = Zigbee2MqttSirenWarning.PercentToWarningLevel(vol);
        }

        if (strobe is { } strobeValue && d.Strobe is { } strobeFeature)
        {
            warning[strobeFeature.StateKey] = strobeValue;
        }

        if (duration is { } dur)
        {
            warning["duration"] = dur;
        }

        if (warning.Count > 0)
        {
            wire[d.WarningWrapperKey] = warning;
        }
    }

    private static void TranslateHumidifier(DeviceCommandReader reader, DiscoveredHumidifierDevice d, Dictionary<string, object?> wire)
    {
        if (reader.GetToggleWire(HumidifierIsOnKey, OnOffWireMap) is { } isOn)
        {
            wire[d.IsOn.StateKey] = isOn;
        }

        AddNumberIfPresent(reader, HumidifierTargetHumidityKey, d.TargetHumidity, wire);

        if (d.Mode is { } mode && reader.GetOpenEnumText(HumidifierModeKey) is { } modeValue)
        {
            wire[mode.StateKey] = modeValue;
        }
    }

    private static void TranslateWaterHeater(DeviceCommandReader reader, DiscoveredWaterHeaterDevice d, Dictionary<string, object?> wire)
    {
        if (reader.GetToggleWire(WaterHeaterIsOnKey, OnOffWireMap) is { } isOn)
        {
            wire[d.IsOn.StateKey] = isOn;
        }

        AddNumberIfPresent(reader, WaterHeaterTargetTemperatureKey, d.TargetTemperature, wire);

        if (d.Mode is { } mode && reader.GetOpenEnumText(WaterHeaterModeKey) is { } modeValue)
        {
            wire[mode.StateKey] = modeValue;
        }

        if (d.AwayMode is { } awayMode && reader.GetToggleWire(WaterHeaterAwayModeKey, OnOffWireMap) is { } awayValue)
        {
            wire[awayMode.StateKey] = awayValue;
        }
    }

    private static void TranslateVacuum(DeviceCommandReader reader, DiscoveredVacuumDevice d, Dictionary<string, object?> wire)
    {
        if (d.Command is { } commandFeature && reader.GetTokenWire(VacuumCommandKey, VacuumCommandWireMap) is { } verb)
        {
            wire[commandFeature.StateKey] = verb;
        }

        if (d.FanSpeed is { } fanSpeedFeature && reader.GetOpenEnumText(VacuumFanSpeedKey) is { } speed)
        {
            wire[fanSpeedFeature.StateKey] = speed;
        }
    }

    private static void TranslateMediaPlayer(DeviceCommandReader reader, DiscoveredMediaPlayerDevice d, Dictionary<string, object?> wire)
    {
        if (d.Command is { } commandFeature && reader.GetTokenWire(MediaPlayerCommandKey, MediaPlayerCommandWireMap) is { } command)
        {
            wire[commandFeature.StateKey] = command;
        }

        if (d.Volume is { } volumeFeature && reader.GetNumber(MediaPlayerVolumeKey) is { } volume)
        {
            wire[volumeFeature.StateKey] = UnitConverters.ClampInt((int)Math.Round(volume, MidpointRounding.AwayFromZero), 0, 100);
        }

        if (d.IsMuted is { } mutedFeature && reader.GetToggleWire(MediaPlayerIsMutedKey, OnOffWireMap) is { } muted)
        {
            wire[mutedFeature.StateKey] = muted;
        }

        if (d.Source is { } sourceFeature && reader.GetOpenEnumText(MediaPlayerSourceKey) is { } source)
        {
            wire[sourceFeature.StateKey] = source;
        }

        if (d.SoundMode is { } soundModeFeature && reader.GetOpenEnumText(MediaPlayerSoundModeKey) is { } soundMode)
        {
            wire[soundModeFeature.StateKey] = soundMode;
        }
    }

    private static void TranslateAlarmControlPanel(DeviceCommandReader reader, DiscoveredAlarmControlPanelDevice d, Dictionary<string, object?> wire)
    {
        if (reader.GetTokenWire(AlarmControlPanelStateKey, AlarmControlPanelStateWireMap) is { } armMode)
        {
            wire[d.State.StateKey] = armMode;
        }
    }

    private static void AddNumberIfPresent(DeviceCommandReader reader, string canonicalKey, DiscoveredNumericFeature? feature, Dictionary<string, object?> wire)
    {
        if (feature is { } f && reader.GetNumber(canonicalKey) is { } value)
        {
            wire[f.StateKey] = value;
        }
    }

    private static void TranslateChannelToggles(
        DeviceCommandReader reader, string root, IReadOnlyCollection<DiscoveredSwitchChannel> channels, Dictionary<string, object?> wire)
    {
        foreach (var value in reader.Values)
        {
            if (value.Kind != CapabilityKind.Toggle ||
                value.BoolValue is not { } isOn ||
                !TryParseChannelKey(value.Key, out var keyRoot, out var index) ||
                !string.Equals(keyRoot, root, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var channel in channels)
            {
                if (channel.Index == index)
                {
                    wire[channel.StateKey] = OnOffWireMap.ToWire(isOn);
                    break;
                }
            }
        }
    }

    private static bool TryParseChannelKey(string key, out string root, out int index)
    {
        root = string.Empty;
        index = -1;

        const string channelsMarker = ".channels[";
        var markerStart = key.IndexOf(channelsMarker, StringComparison.Ordinal);
        if (markerStart <= 0)
        {
            return false;
        }

        var indexStart = markerStart + channelsMarker.Length;
        var indexEnd = key.IndexOf(']', indexStart);
        if (indexEnd < 0)
        {
            return false;
        }

        const string suffix = ".isOn";
        if (!key.AsSpan(indexEnd + 1).Equals(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var indexSpan = key.AsSpan(indexStart, indexEnd - indexStart);
        if (!int.TryParse(indexSpan, NumberStyles.None, CultureInfo.InvariantCulture, out index))
        {
            return false;
        }

        root = key[..markerStart];
        return true;
    }

    private static readonly WireMap<bool> OnOffWireMap = WireMap.Toggle();

    private static readonly WireMap<string> PowerOnBehaviorWireMap = WireMap.Tokens(PowerOnBehaviorTokens.All)
        .Map(PowerOnBehaviorTokens.StayOff, "OFF")
        .Map(PowerOnBehaviorTokens.TurnOn, "ON")
        .Map(PowerOnBehaviorTokens.Previous, "previous")
        .Build();

    private static readonly WireMap<string> ClimateModeWireMap = WireMap.Tokens(ClimateModeTokens.All)
        .Map(ClimateModeTokens.SystemOff, "off")
        .Map(ClimateModeTokens.Heat, "heat")
        .Map(ClimateModeTokens.Cool, "cool")
        .Map(ClimateModeTokens.Auto, "auto")
        .Map(ClimateModeTokens.Dry, "dry")
        .Map(ClimateModeTokens.FanOnly, "fan_only")
        .Build();

    private static readonly WireMap<string> ClimatePresetWireMap = WireMap.Tokens(ClimatePresetTokens.All)
        .Map(ClimatePresetTokens.Comfort, "comfort")
        .Map(ClimatePresetTokens.Eco, "eco")
        .Map(ClimatePresetTokens.Away, "away")
        .Map(ClimatePresetTokens.Boost, "boost")
        .Map(ClimatePresetTokens.Manual, "manual")
        .Map(ClimatePresetTokens.Home, "home")
        .Map(ClimatePresetTokens.Sleep, "sleep")
        .Map(ClimatePresetTokens.Activity, "activity")
        .Build();

    private static readonly WireMap<string> ChildLockWireMap = WireMap.Tokens(ChildLockTokens.All)
        .Map(ChildLockTokens.Locked, "LOCK")
        .Map(ChildLockTokens.Unlocked, "UNLOCK")
        .Build();

    private static readonly WireMap<string> EnabledDisabledWireMap = WireMap.Tokens(EnabledDisabledTokens.All)
        .Map(EnabledDisabledTokens.Enabled, "ON")
        .Map(EnabledDisabledTokens.Disabled, "OFF")
        .Build();

    private static readonly WireMap<string> ScheduleWeekWireMap = WireMap.Tokens(ScheduleWeekTokens.All)
        .Map(ScheduleWeekTokens.WeekdaysWeekend, "5+2")
        .Map(ScheduleWeekTokens.SixOne, "6+1")
        .Map(ScheduleWeekTokens.EveryDay, "7")
        .Map(ScheduleWeekTokens.PerDay, "per_day")
        .Build();

    private static readonly WireMap<string> CoverStateWireMap = WireMap.Tokens(CoverStateTokens.All)
        .Map(CoverStateTokens.Open, "OPEN")
        .Map(CoverStateTokens.Close, "CLOSE")
        .Map(CoverStateTokens.Stop, "STOP")
        .Build();

    private static readonly WireMap<string> LockStateWireMap = WireMap.Tokens(LockStateTokens.All)
        .Map(LockStateTokens.Locked, "LOCK")
        .Map(LockStateTokens.Unlocked, "UNLOCK")
        .Map(LockStateTokens.Unlatched, "OPEN")
        .Build();

    private static readonly WireMap<string> FanModeWireMap = WireMap.Tokens(FanModeTokens.All)
        .Map(FanModeTokens.Stopped, "off")
        .Map(FanModeTokens.Low, "low")
        .Map(FanModeTokens.Medium, "medium")
        .Map(FanModeTokens.High, "high")
        .Map(FanModeTokens.Auto, "auto")
        .Build();

    private static readonly WireMap<string> ClimateFanModeWireMap = WireMap.Tokens(ClimateFanModeTokens.All)
        .Map(ClimateFanModeTokens.Auto, "auto")
        .Map(ClimateFanModeTokens.Low, "low")
        .Map(ClimateFanModeTokens.Medium, "medium")
        .Map(ClimateFanModeTokens.High, "high")
        .Map(ClimateFanModeTokens.Turbo, "turbo")
        .Build();

    private static readonly WireMap<string> ClimateSwingModeWireMap = WireMap.Tokens(ClimateSwingModeTokens.All)
        .Map(ClimateSwingModeTokens.Off, "off")
        .Map(ClimateSwingModeTokens.On, "on")
        .Map(ClimateSwingModeTokens.Auto, "auto")
        .Map(ClimateSwingModeTokens.Low, "low")
        .Map(ClimateSwingModeTokens.Mid, "mid")
        .Map(ClimateSwingModeTokens.High, "high")
        .Map(ClimateSwingModeTokens.Top, "top")
        .Build();

    private static readonly WireMap<string> FanDirectionWireMap = WireMap.Tokens(FanDirectionTokens.All)
        .Map(FanDirectionTokens.Forward, "forward")
        .Map(FanDirectionTokens.Reverse, "reverse")
        .Build();

    private static readonly WireMap<bool> ValveIsOpenWireMap = WireMap.Toggle("OPEN", "CLOSE");

    private static readonly WireMap<string> VacuumCommandWireMap = WireMap.Tokens(VacuumCommandTokens.All)
        .Map(VacuumCommandTokens.Start, "start")
        .Map(VacuumCommandTokens.Pause, "pause")
        .Map(VacuumCommandTokens.Stop, "stop")
        .Map(VacuumCommandTokens.ReturnToBase, "return_to_base")
        .Map(VacuumCommandTokens.Locate, "locate")
        .Build();

    private static readonly WireMap<string> MediaPlayerCommandWireMap = WireMap.Tokens(MediaPlayerCommandTokens.All)
        .Map(MediaPlayerCommandTokens.Play, "play")
        .Map(MediaPlayerCommandTokens.Pause, "pause")
        .Map(MediaPlayerCommandTokens.Stop, "stop")
        .Map(MediaPlayerCommandTokens.Next, "next")
        .Map(MediaPlayerCommandTokens.Previous, "previous")
        .Build();

    private static readonly WireMap<string> AlarmControlPanelStateWireMap = WireMap.Tokens(AlarmControlPanelStateTokens.Targets)
        .Map(AlarmControlPanelStateTokens.Disarmed, "disarm")
        .Map(AlarmControlPanelStateTokens.ArmedAway, "arm_all_zones")
        .Map(AlarmControlPanelStateTokens.ArmedHome, "arm_day_zones")
        .Map(AlarmControlPanelStateTokens.ArmedNight, "arm_night_zones")
        .Map(AlarmControlPanelStateTokens.ArmedVacation, "arm_all_zones")
        .Map(AlarmControlPanelStateTokens.ArmedCustomBypass, "arm_all_zones")
        .Build();
}
