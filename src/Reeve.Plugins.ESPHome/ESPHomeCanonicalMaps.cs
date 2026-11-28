using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.ESPHome;

internal static class ESPHomeCanonicalMaps
{
    public static readonly ValueMap<string> LockState = EnumTokenMap
        .Validated(LockStateTokens.All)
        .Map("Locked", LockStateTokens.Locked)
        .Map("locked", LockStateTokens.Locked)
        .Map("Unlocked", LockStateTokens.Unlocked)
        .Map("unlocked", LockStateTokens.Unlocked)
        .Map("Jammed", LockStateTokens.Jammed)
        .Map("jammed", LockStateTokens.Jammed)
        .Map("Unknown", LockStateTokens.Unknown)
        .Map("unknown", LockStateTokens.Unknown)
        .Build();

    public static readonly ValueMap<string> ClimateMode = EnumTokenMap
        .Validated(ClimateModeTokens.All)
        .Map("Off", ClimateModeTokens.SystemOff)
        .Map("off", ClimateModeTokens.SystemOff)
        .Map("Heat", ClimateModeTokens.Heat)
        .Map("heat", ClimateModeTokens.Heat)
        .Map("Cool", ClimateModeTokens.Cool)
        .Map("cool", ClimateModeTokens.Cool)
        .Map("Auto", ClimateModeTokens.Auto)
        .Map("auto", ClimateModeTokens.Auto)
        .Map("Dry", ClimateModeTokens.Dry)
        .Map("dry", ClimateModeTokens.Dry)
        .Map("FanOnly", ClimateModeTokens.FanOnly)
        .Map("fan_only", ClimateModeTokens.FanOnly)
        .Build();

    public static readonly ValueMap<string> FanMode = EnumTokenMap
        .Validated(FanModeTokens.All)
        .Map("off", FanModeTokens.Stopped)
        .Map("stopped", FanModeTokens.Stopped)
        .Map("low", FanModeTokens.Low)
        .Map("medium", FanModeTokens.Medium)
        .Map("high", FanModeTokens.High)
        .Map("auto", FanModeTokens.Auto)
        .Build();
}
