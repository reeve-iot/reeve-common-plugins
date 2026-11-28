using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal static class Zigbee2MqttCanonicalMaps
{
    public static readonly ValueMap<string> PowerOnBehavior = EnumTokenMap
        .Validated(PowerOnBehaviorTokens.All)
        .Map("off", PowerOnBehaviorTokens.StayOff)
        .Map("OFF", PowerOnBehaviorTokens.StayOff)
        .Map("stay_off", PowerOnBehaviorTokens.StayOff)
        .Map("on", PowerOnBehaviorTokens.TurnOn)
        .Map("ON", PowerOnBehaviorTokens.TurnOn)
        .Map("turn_on", PowerOnBehaviorTokens.TurnOn)
        .Map("previous", PowerOnBehaviorTokens.Previous)
        .Map("restore", PowerOnBehaviorTokens.Previous)
        .Map("restore_last", PowerOnBehaviorTokens.Previous)
        .Build();

    public static readonly ValueMap<string> ClimateMode = EnumTokenMap
        .Validated(ClimateModeTokens.All)
        .Map("off", ClimateModeTokens.SystemOff)
        .Map("system_off", ClimateModeTokens.SystemOff)
        .Map("heat", ClimateModeTokens.Heat)
        .Map("cool", ClimateModeTokens.Cool)
        .Map("auto", ClimateModeTokens.Auto)
        .Map("dry", ClimateModeTokens.Dry)
        .Map("fan_only", ClimateModeTokens.FanOnly)
        .Build();

    public static readonly ValueMap<string> ClimateRunningState = EnumTokenMap
        .Validated(ClimateRunningStateTokens.All)
        .Map("idle", ClimateRunningStateTokens.Idle)
        .Map("off", ClimateRunningStateTokens.Idle)
        .Map("heat", ClimateRunningStateTokens.Heat)
        .Map("heating", ClimateRunningStateTokens.Heat)
        .Map("cool", ClimateRunningStateTokens.Cool)
        .Map("cooling", ClimateRunningStateTokens.Cool)
        .Build();

    public static readonly ValueMap<string> ClimatePreset = EnumTokenMap
        .Validated(ClimatePresetTokens.All)
        .Map("comfort", ClimatePresetTokens.Comfort)
        .Map("eco", ClimatePresetTokens.Eco)
        .Map("away", ClimatePresetTokens.Away)
        .Map("boost", ClimatePresetTokens.Boost)
        .Map("manual", ClimatePresetTokens.Manual)
        .Map("none", ClimatePresetTokens.Manual)
        .Map("home", ClimatePresetTokens.Home)
        .Map("sleep", ClimatePresetTokens.Sleep)
        .Map("activity", ClimatePresetTokens.Activity)
        .Build();

    public static readonly ValueMap<string> ClimateFanMode = EnumTokenMap
        .Validated(ClimateFanModeTokens.All)
        .Map("auto", ClimateFanModeTokens.Auto)
        .Map("low", ClimateFanModeTokens.Low)
        .Map("medium", ClimateFanModeTokens.Medium)
        .Map("mid", ClimateFanModeTokens.Medium)
        .Map("high", ClimateFanModeTokens.High)
        .Map("turbo", ClimateFanModeTokens.Turbo)
        .Build();

    public static readonly ValueMap<string> ClimateSwingMode = EnumTokenMap
        .Validated(ClimateSwingModeTokens.All)
        .Map("off", ClimateSwingModeTokens.Off)
        .Map("OFF", ClimateSwingModeTokens.Off)
        .Map("on", ClimateSwingModeTokens.On)
        .Map("ON", ClimateSwingModeTokens.On)
        .Map("auto", ClimateSwingModeTokens.Auto)
        .Map("low", ClimateSwingModeTokens.Low)
        .Map("mid", ClimateSwingModeTokens.Mid)
        .Map("high", ClimateSwingModeTokens.High)
        .Map("top", ClimateSwingModeTokens.Top)
        .Build();

    public static readonly ValueMap<string> ChildLock = EnumTokenMap
        .Validated(ChildLockTokens.All)
        .Map("LOCK", ChildLockTokens.Locked)
        .Map("locked", ChildLockTokens.Locked)
        .Map("ON", ChildLockTokens.Locked)
        .Map("on", ChildLockTokens.Locked)
        .Map("true", ChildLockTokens.Locked)
        .Map("UNLOCK", ChildLockTokens.Unlocked)
        .Map("unlocked", ChildLockTokens.Unlocked)
        .Map("OFF", ChildLockTokens.Unlocked)
        .Map("off", ChildLockTokens.Unlocked)
        .Map("false", ChildLockTokens.Unlocked)
        .Build();

    public static readonly ValueMap<string> EnabledDisabled = EnumTokenMap
        .Validated(EnabledDisabledTokens.All)
        .Map("ON", EnabledDisabledTokens.Enabled)
        .Map("on", EnabledDisabledTokens.Enabled)
        .Map("enabled", EnabledDisabledTokens.Enabled)
        .Map("ENABLE", EnabledDisabledTokens.Enabled)
        .Map("true", EnabledDisabledTokens.Enabled)
        .Map("OFF", EnabledDisabledTokens.Disabled)
        .Map("off", EnabledDisabledTokens.Disabled)
        .Map("disabled", EnabledDisabledTokens.Disabled)
        .Map("DISABLE", EnabledDisabledTokens.Disabled)
        .Map("false", EnabledDisabledTokens.Disabled)
        .Build();

    public static readonly ValueMap<string> ScheduleWeek = EnumTokenMap
        .Validated(ScheduleWeekTokens.All)
        .Map("5+2", ScheduleWeekTokens.WeekdaysWeekend)
        .Map("weekdays_weekend", ScheduleWeekTokens.WeekdaysWeekend)
        .Map("6+1", ScheduleWeekTokens.SixOne)
        .Map("six_one", ScheduleWeekTokens.SixOne)
        .Map("7", ScheduleWeekTokens.EveryDay)
        .Map("every_day", ScheduleWeekTokens.EveryDay)
        .Map("per_day", ScheduleWeekTokens.PerDay)
        .Build();

    public static readonly ValueMap<string> FanMode = EnumTokenMap
        .Validated(FanModeTokens.All)
        .Map("off", FanModeTokens.Stopped)
        .Map("stopped", FanModeTokens.Stopped)
        .Map("low", FanModeTokens.Low)
        .Map("medium", FanModeTokens.Medium)
        .Map("high", FanModeTokens.High)
        .Map("auto", FanModeTokens.Auto)
        .Map("smart", FanModeTokens.Auto)
        .Build();

    public static readonly ValueMap<string> FanDirection = EnumTokenMap
        .Validated(FanDirectionTokens.All)
        .Map("forward", FanDirectionTokens.Forward)
        .Map("Forward", FanDirectionTokens.Forward)
        .Map("reverse", FanDirectionTokens.Reverse)
        .Map("Reverse", FanDirectionTokens.Reverse)
        .Build();

    public static readonly ValueMap<string> CoverState = EnumTokenMap
        .Validated(CoverStateTokens.All)
        .Map("OPEN", CoverStateTokens.Open)
        .Map("open", CoverStateTokens.Open)
        .Map("CLOSE", CoverStateTokens.Close)
        .Map("close", CoverStateTokens.Close)
        .Map("STOP", CoverStateTokens.Stop)
        .Map("stop", CoverStateTokens.Stop)
        .Map("OPENING", CoverStateTokens.Opening)
        .Map("opening", CoverStateTokens.Opening)
        .Map("CLOSING", CoverStateTokens.Closing)
        .Map("closing", CoverStateTokens.Closing)
        .Build();

    public static readonly ValueMap<string> ValveState = EnumTokenMap
        .Validated(ValveStateTokens.All)
        .Map("OPENING", ValveStateTokens.Opening)
        .Map("opening", ValveStateTokens.Opening)
        .Map("CLOSING", ValveStateTokens.Closing)
        .Map("closing", ValveStateTokens.Closing)
        .Map("STOPPED", ValveStateTokens.Stopped)
        .Map("stopped", ValveStateTokens.Stopped)
        .Build();

    public static readonly ValueMap<string> AlarmControlPanelState = EnumTokenMap
        .Validated(AlarmControlPanelStateTokens.All)
        .Map("disarm", AlarmControlPanelStateTokens.Disarmed)
        .Map("disarmed", AlarmControlPanelStateTokens.Disarmed)
        .Map("arm_all_zones", AlarmControlPanelStateTokens.ArmedAway)
        .Map("arm_away", AlarmControlPanelStateTokens.ArmedAway)
        .Map("armed_away", AlarmControlPanelStateTokens.ArmedAway)
        .Map("arm_day_zones", AlarmControlPanelStateTokens.ArmedHome)
        .Map("arm_home", AlarmControlPanelStateTokens.ArmedHome)
        .Map("arm_stay", AlarmControlPanelStateTokens.ArmedHome)
        .Map("armed_home", AlarmControlPanelStateTokens.ArmedHome)
        .Map("arm_night_zones", AlarmControlPanelStateTokens.ArmedNight)
        .Map("arm_night", AlarmControlPanelStateTokens.ArmedNight)
        .Map("armed_night", AlarmControlPanelStateTokens.ArmedNight)
        .Map("armed_vacation", AlarmControlPanelStateTokens.ArmedVacation)
        .Map("armed_custom_bypass", AlarmControlPanelStateTokens.ArmedCustomBypass)
        .Map("pending", AlarmControlPanelStateTokens.Pending)
        .Map("arming", AlarmControlPanelStateTokens.Arming)
        .Map("disarming", AlarmControlPanelStateTokens.Disarming)
        .Map("triggered", AlarmControlPanelStateTokens.Triggered)
        .Build();

    public static readonly ValueMap<string> LockState = EnumTokenMap
        .Validated(LockStateTokens.All)
        .Map("LOCK", LockStateTokens.Locked)
        .Map("locked", LockStateTokens.Locked)
        .Map("UNLOCK", LockStateTokens.Unlocked)
        .Map("unlocked", LockStateTokens.Unlocked)
        .Map("JAMMED", LockStateTokens.Jammed)
        .Map("jammed", LockStateTokens.Jammed)
        .Map("UNKNOWN", LockStateTokens.Unknown)
        .Map("unknown", LockStateTokens.Unknown)
        .Map("LOCKING", LockStateTokens.Locking)
        .Map("locking", LockStateTokens.Locking)
        .Map("UNLOCKING", LockStateTokens.Unlocking)
        .Map("unlocking", LockStateTokens.Unlocking)
        .Map("OPEN", LockStateTokens.Unlatched)
        .Map("unlatched", LockStateTokens.Unlatched)
        .Build();

    public static readonly ValueMap<string> DoorState = EnumTokenMap
        .Validated(DoorStateTokens.All)
        .Map("open", DoorStateTokens.Open)
        .Map("OPEN", DoorStateTokens.Open)
        .Map("closed", DoorStateTokens.Closed)
        .Map("CLOSED", DoorStateTokens.Closed)
        .Map("opening", DoorStateTokens.Opening)
        .Map("OPENING", DoorStateTokens.Opening)
        .Map("closing", DoorStateTokens.Closing)
        .Map("CLOSING", DoorStateTokens.Closing)
        .Map("ajar", DoorStateTokens.Ajar)
        .Map("AJAR", DoorStateTokens.Ajar)
        .Build();

    public static readonly ValueMap<string> CoverDeviceClass = EnumTokenMap
        .Validated(CoverDeviceClassTokens.All)
        .Map("garage", CoverDeviceClassTokens.Garage)
        .Map("blind", CoverDeviceClassTokens.Blind)
        .Map("curtain", CoverDeviceClassTokens.Curtain)
        .Map("shade", CoverDeviceClassTokens.Shade)
        .Build();

    public static readonly ValueMap<string> VacuumActivity = EnumTokenMap
        .Validated(VacuumActivityTokens.All)
        .Map("cleaning", VacuumActivityTokens.Cleaning)
        .Map("clean", VacuumActivityTokens.Cleaning)
        .Map("docked", VacuumActivityTokens.Docked)
        .Map("charging", VacuumActivityTokens.Docked)
        .Map("idle", VacuumActivityTokens.Idle)
        .Map("standby", VacuumActivityTokens.Idle)
        .Map("stop", VacuumActivityTokens.Idle)
        .Map("paused", VacuumActivityTokens.Paused)
        .Map("pause", VacuumActivityTokens.Paused)
        .Map("returning", VacuumActivityTokens.Returning)
        .Map("return", VacuumActivityTokens.Returning)
        .Map("go_home", VacuumActivityTokens.Returning)
        .Map("error", VacuumActivityTokens.Error)
        .Map("fault", VacuumActivityTokens.Error)
        .Build();

    public static readonly ValueMap<string> VacuumCommand = EnumTokenMap
        .Validated(VacuumCommandTokens.All)
        .Map("start", VacuumCommandTokens.Start)
        .Map("pause", VacuumCommandTokens.Pause)
        .Map("stop", VacuumCommandTokens.Stop)
        .Map("returnToBase", VacuumCommandTokens.ReturnToBase)
        .Map("return_to_base", VacuumCommandTokens.ReturnToBase)
        .Map("locate", VacuumCommandTokens.Locate)
        .Build();

    public static readonly ValueMap<string> HumidifierDeviceClass = EnumTokenMap
        .Validated(HumidifierDeviceClassTokens.All)
        .Map("humidifier", HumidifierDeviceClassTokens.Humidifier)
        .Map("dehumidifier", HumidifierDeviceClassTokens.Dehumidifier)
        .Build();

    public static readonly ValueMap<string> MediaPlayerState = EnumTokenMap
        .Validated(MediaPlayerStateTokens.All)
        .Map("off", MediaPlayerStateTokens.Off)
        .Map("idle", MediaPlayerStateTokens.Idle)
        .Map("playing", MediaPlayerStateTokens.Playing)
        .Map("paused", MediaPlayerStateTokens.Paused)
        .Map("buffering", MediaPlayerStateTokens.Buffering)
        .Map("standby", MediaPlayerStateTokens.Standby)
        .Map("on", MediaPlayerStateTokens.On)
        .Build();

    public static readonly ValueMap<string> MediaPlayerCommand = EnumTokenMap
        .Validated(MediaPlayerCommandTokens.All)
        .Map("play", MediaPlayerCommandTokens.Play)
        .Map("pause", MediaPlayerCommandTokens.Pause)
        .Map("stop", MediaPlayerCommandTokens.Stop)
        .Map("next", MediaPlayerCommandTokens.Next)
        .Map("previous", MediaPlayerCommandTokens.Previous)
        .Build();

    public static readonly IReadOnlyDictionary<string, double> BatteryStatePercent =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["low"] = 10,
            ["middle"] = 50,
            ["medium"] = 50,
            ["high"] = 100,
        };
}
