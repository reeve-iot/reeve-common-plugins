using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Plugins.Meross.Devices;

internal static class MerossCanonicalMaps
{
    public const int LightCapacityRgb = 1;
    public const int LightCapacityTemperature = 2;
    public const int LightCapacityLuminance = 4;

    public const int KelvinMin = 2700;
    public const int KelvinMax = 6500;
    private const int LightTemperatureMin = 1;
    private const int LightTemperatureMax = 100;

    public const int ThermostatManualMode = 4;
    public const int ThermostatSummerModeCool = 2;
    public const int ValveCustomMode = 0;

    public const int RollerShutterIdle = 0;
    public const int RollerShutterOpening = 1;
    public const int RollerShutterClosing = 2;
    public const int RollerShutterStop = -1;

    public const double TemperatureScale = 10d;

    private static readonly Dictionary<int, string> ThermostatPresets = new()
    {
        [0] = ClimatePresetTokens.Comfort,
        [1] = ClimatePresetTokens.Sleep,
        [2] = ClimatePresetTokens.Eco,
        [ThermostatManualMode] = ClimatePresetTokens.Manual,
    };

    private static readonly Dictionary<string, int> ThermostatPresetCommands = new(StringComparer.Ordinal)
    {
        [ClimatePresetTokens.Comfort] = 0,
        [ClimatePresetTokens.Sleep] = 1,
        [ClimatePresetTokens.Eco] = 2,
        [ClimatePresetTokens.Manual] = ThermostatManualMode,
    };

    private static readonly Dictionary<int, string> ValvePresets = new()
    {
        [ValveCustomMode] = ClimatePresetTokens.Manual,
        [1] = ClimatePresetTokens.Comfort,
        [2] = ClimatePresetTokens.Eco,
        [4] = ClimatePresetTokens.Away,
    };

    private static readonly Dictionary<string, int> ValvePresetCommands = new(StringComparer.Ordinal)
    {
        [ClimatePresetTokens.Manual] = ValveCustomMode,
        [ClimatePresetTokens.Comfort] = 1,
        [ClimatePresetTokens.Eco] = 2,
        [ClimatePresetTokens.Away] = 4,
    };

    private static readonly HashSet<int> SmokeAlarmStatuses = [24, 25, 26, 27];
    private static readonly HashSet<int> SmokeDetectedStatuses = [25, 27];
    private static readonly HashSet<int> SmokeFaultStatuses = [17, 18, 19, 20, 21, 22];
    private static readonly HashSet<int> SmokeMutedStatuses = [20, 21, 22, 26, 27];
    private const int SmokeTestStatus = 23;
    private const int SmokeNormalStatus = 170;

    public static IReadOnlyCollection<string> ThermostatPresetTokens => ThermostatPresets.Values;

    public static IReadOnlyCollection<string> ValvePresetTokens => ValvePresets.Values;

    public static string? ThermostatPreset(int? mode) =>
        mode is { } value && ThermostatPresets.TryGetValue(value, out var token) ? token : null;

    public static int? ThermostatPresetCommand(string token) =>
        ThermostatPresetCommands.TryGetValue(token, out var mode) ? mode : null;

    public static string? ValvePreset(int? mode) =>
        mode is { } value && ValvePresets.TryGetValue(value, out var token) ? token : null;

    public static int? ValvePresetCommand(string token) =>
        ValvePresetCommands.TryGetValue(token, out var mode) ? mode : null;

    public static int LightTemperatureToKelvin(int temperature) =>
        (int)Math.Round(KelvinMin + ((Math.Clamp(temperature, LightTemperatureMin, LightTemperatureMax) - LightTemperatureMin)
            * (double)(KelvinMax - KelvinMin) / (LightTemperatureMax - LightTemperatureMin)));

    public static int KelvinToLightTemperature(double kelvin) =>
        (int)Math.Round(LightTemperatureMin + ((Math.Clamp(kelvin, KelvinMin, KelvinMax) - KelvinMin)
            * (LightTemperatureMax - LightTemperatureMin) / (KelvinMax - KelvinMin)));

    public static double? Temperature(double? tenths) => tenths / TemperatureScale;

    public static int TemperatureCommand(double celsius) => (int)Math.Round(celsius * TemperatureScale);

    public static SmokeReading? Smoke(int? status)
    {
        if (status is not { } value)
        {
            return null;
        }

        if (value == SmokeNormalStatus)
        {
            return new SmokeReading(false, AlarmStateTokens.Normal, false, false, false);
        }

        if (value == SmokeTestStatus)
        {
            return new SmokeReading(false, AlarmStateTokens.Normal, false, false, true);
        }

        if (SmokeAlarmStatuses.Contains(value))
        {
            return new SmokeReading(
                SmokeDetectedStatuses.Contains(value), AlarmStateTokens.Critical, false, SmokeMutedStatuses.Contains(value), false);
        }

        return SmokeFaultStatuses.Contains(value)
            ? new SmokeReading(false, AlarmStateTokens.Warning, true, SmokeMutedStatuses.Contains(value), false)
            : null;
    }
}

internal sealed record SmokeReading(bool Smoke, string AlarmState, bool Fault, bool Muted, bool Test);
