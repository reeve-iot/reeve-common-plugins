using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.MideaAc.Canonical;

internal static class MideaCanonicalMaps
{
    public static readonly ValueMap<string> Mode = EnumTokenMap
        .Validated(ClimateModeTokens.All)
        .Map("auto", ClimateModeTokens.Auto)
        .Map("cool", ClimateModeTokens.Cool)
        .Map("dry", ClimateModeTokens.Dry)
        .Map("heat", ClimateModeTokens.Heat)
        .Map("fan_only", ClimateModeTokens.FanOnly)
        .Map("off", ClimateModeTokens.SystemOff)
        .Map("system_off", ClimateModeTokens.SystemOff)
        .Build();

    public static readonly WireMap<string> ModeWire = WireMap.Tokens(ClimateModeTokens.All)
        .Map(ClimateModeTokens.Auto, "auto")
        .Map(ClimateModeTokens.Cool, "cool")
        .Map(ClimateModeTokens.Dry, "dry")
        .Map(ClimateModeTokens.Heat, "heat")
        .Map(ClimateModeTokens.FanOnly, "fan_only")
        .Map(ClimateModeTokens.SystemOff, "off")
        .Build();

    public static readonly WireMap<string> FanModeWire = WireMap.Tokens(ClimateFanModeTokens.All)
        .Map(ClimateFanModeTokens.Auto, "auto")
        .Map(ClimateFanModeTokens.Low, "low")
        .Map(ClimateFanModeTokens.Medium, "medium")
        .Map(ClimateFanModeTokens.High, "high")
        .Map(ClimateFanModeTokens.Turbo, "turbo")
        .Build();

    public static readonly WireMap<string> SwingWire = WireMap.Tokens(ClimateSwingModeTokens.All)
        .Map(ClimateSwingModeTokens.Off, "off")
        .Map(ClimateSwingModeTokens.On, "on")
        .Build();

    public static readonly WireMap<string> PresetWire = WireMap.Tokens(ClimatePresetTokens.All)
        .Map(ClimatePresetTokens.Eco, "eco")
        .Map(ClimatePresetTokens.Manual, "manual")
        .Build();

    public static string? FanTokenFor(Device.MideaFanSpeed speed) => speed switch
    {
        Device.MideaFanSpeed.Auto => ClimateFanModeTokens.Auto,
        Device.MideaFanSpeed.Silent => ClimateFanModeTokens.Low,
        Device.MideaFanSpeed.Low => ClimateFanModeTokens.Low,
        Device.MideaFanSpeed.Medium => ClimateFanModeTokens.Medium,
        Device.MideaFanSpeed.High => ClimateFanModeTokens.High,
        Device.MideaFanSpeed.Max => ClimateFanModeTokens.High,
        _ => null,
    };

    public static string? ModeTokenFor(Device.MideaOperationMode mode) => mode switch
    {
        Device.MideaOperationMode.Auto => ClimateModeTokens.Auto,
        Device.MideaOperationMode.Cool => ClimateModeTokens.Cool,
        Device.MideaOperationMode.Dry => ClimateModeTokens.Dry,
        Device.MideaOperationMode.SmartDry => ClimateModeTokens.Dry,
        Device.MideaOperationMode.Heat => ClimateModeTokens.Heat,
        Device.MideaOperationMode.FanOnly => ClimateModeTokens.FanOnly,
        _ => null,
    };

    public static Device.MideaOperationMode? DeviceModeFor(string canonicalToken) => canonicalToken switch
    {
        ClimateModeTokens.Auto => Device.MideaOperationMode.Auto,
        ClimateModeTokens.Cool => Device.MideaOperationMode.Cool,
        ClimateModeTokens.Dry => Device.MideaOperationMode.Dry,
        ClimateModeTokens.Heat => Device.MideaOperationMode.Heat,
        ClimateModeTokens.FanOnly => Device.MideaOperationMode.FanOnly,
        _ => null,
    };

    public static byte? DeviceFanSpeedFor(string canonicalToken) => canonicalToken switch
    {
        ClimateFanModeTokens.Auto => (byte)Device.MideaFanSpeed.Auto,
        ClimateFanModeTokens.Low => (byte)Device.MideaFanSpeed.Low,
        ClimateFanModeTokens.Medium => (byte)Device.MideaFanSpeed.Medium,
        ClimateFanModeTokens.High => (byte)Device.MideaFanSpeed.High,
        _ => null,
    };
}
