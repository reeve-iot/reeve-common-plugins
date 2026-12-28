using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Plugins.LgThinQ.Devices;

internal static class ThinQMaps
{
    public const string PowerOn = "POWER_ON";
    public const string PowerOff = "POWER_OFF";
    public const string Start = "START";
    public const string Stop = "STOP";

    public const string Cool = "COOL";
    public const string Heat = "HEAT";
    public const string Auto = "AUTO";
    public const string EnergySaving = "ENERGY_SAVING";

    private static readonly Dictionary<string, string> ClimateModes = new(StringComparer.Ordinal)
    {
        [Cool] = ClimateModeTokens.Cool,
        [Heat] = ClimateModeTokens.Heat,
        [Auto] = ClimateModeTokens.Auto,
        ["AIR_DRY"] = ClimateModeTokens.Dry,
        ["FAN"] = ClimateModeTokens.FanOnly,
        [EnergySaving] = ClimateModeTokens.Cool,
    };

    private static readonly Dictionary<string, string> ClimateModeCommands = new(StringComparer.Ordinal)
    {
        [ClimateModeTokens.Cool] = Cool,
        [ClimateModeTokens.Heat] = Heat,
        [ClimateModeTokens.Auto] = Auto,
        [ClimateModeTokens.Dry] = "AIR_DRY",
        [ClimateModeTokens.FanOnly] = "FAN",
    };

    private static readonly Dictionary<string, string> ClimateFanModes = new(StringComparer.Ordinal)
    {
        ["LOW"] = ClimateFanModeTokens.Low,
        ["MID"] = ClimateFanModeTokens.Medium,
        ["HIGH"] = ClimateFanModeTokens.High,
        ["TURBO"] = ClimateFanModeTokens.Turbo,
        ["POWER"] = ClimateFanModeTokens.Turbo,
        ["AUTO"] = ClimateFanModeTokens.Auto,
        ["NATURE"] = ClimateFanModeTokens.Auto,
    };

    private static readonly Dictionary<string, string[]> ClimateFanModeCommands = new(StringComparer.Ordinal)
    {
        [ClimateFanModeTokens.Low] = ["LOW"],
        [ClimateFanModeTokens.Medium] = ["MID"],
        [ClimateFanModeTokens.High] = ["HIGH"],
        [ClimateFanModeTokens.Turbo] = ["TURBO", "POWER"],
        [ClimateFanModeTokens.Auto] = ["AUTO", "NATURE"],
    };

    private static readonly Dictionary<string, string> PurifierFanModes = new(StringComparer.Ordinal)
    {
        ["LOW"] = FanModeTokens.Low,
        ["MID"] = FanModeTokens.Medium,
        ["HIGH"] = FanModeTokens.High,
        ["AUTO"] = FanModeTokens.Auto,
    };

    private static readonly Dictionary<string, string[]> PurifierFanModeCommands = new(StringComparer.Ordinal)
    {
        [FanModeTokens.Low] = ["LOW"],
        [FanModeTokens.Medium] = ["MID"],
        [FanModeTokens.High] = ["HIGH"],
        [FanModeTokens.Auto] = ["AUTO"],
    };

    private static readonly Dictionary<string, string> AirQualities = new(StringComparer.Ordinal)
    {
        ["GOOD"] = AirQualityTokens.Good,
        ["NORMAL"] = AirQualityTokens.Moderate,
        ["MODERATE"] = AirQualityTokens.Moderate,
        ["BAD"] = AirQualityTokens.Poor,
        ["UNHEALTHY"] = AirQualityTokens.Poor,
        ["VERY_BAD"] = AirQualityTokens.VeryPoor,
        ["POOR"] = AirQualityTokens.VeryPoor,
    };

    private static readonly Dictionary<string, string> OperationalStates = Group(
        (ApplianceOperationalStateTokens.Stopped,
            ["POWER_OFF", "INITIAL", "RESERVED", "END", "SLEEP", "FROZEN_PREVENT_INITIAL", "FIRMWARE"]),
        (ApplianceOperationalStateTokens.Paused, ["PAUSE", "FROZEN_PREVENT_PAUSE", "RINSE_HOLD"]),
        (ApplianceOperationalStateTokens.Error, ["ERROR"]),
        (ApplianceOperationalStateTokens.Running,
        [
            "RUNNING", "FROZEN_PREVENT_RUNNING", "DETECTING", "DETERGENT_AMOUNT", "DISPENSING", "ADD_DRAIN", "PREWASH",
            "SOAKING", "STEAM_SOFTENING", "RINSING", "SPINNING", "REFRESHING", "DRYING", "COOLING", "WRINKLE_CARE",
        ]));

    public static string? ClimateMode(string? wire) => Token(ClimateModes, wire);

    public static string? ClimateModeCommand(string token) => ClimateModeCommands.GetValueOrDefault(token);

    public static IEnumerable<string> OfferedClimateModes(IReadOnlyList<string> offered) =>
        ClimateModeCommands.Where(entry => offered.Contains(entry.Value)).Select(entry => entry.Key);

    public static string? ClimateFanMode(string? wire) => Token(ClimateFanModes, wire);

    public static string? ClimateFanModeCommand(string token, IReadOnlyList<string> offered) =>
        Command(ClimateFanModeCommands, token, offered);

    public static string? PurifierFanMode(string? wire) => Token(PurifierFanModes, wire);

    public static string? PurifierFanModeCommand(string token, IReadOnlyList<string> offered) =>
        Command(PurifierFanModeCommands, token, offered);

    public static string? AirQuality(string? wire) => Token(AirQualities, wire);

    public static string? OperationalState(string? wire) => Token(OperationalStates, wire);

    public static string Open(string wire) => wire.ToLowerInvariant();

    private static string? Token(Dictionary<string, string> map, string? wire) =>
        wire is null ? null : map.GetValueOrDefault(wire);

    private static string? Command(Dictionary<string, string[]> map, string token, IReadOnlyList<string> offered) =>
        map.GetValueOrDefault(token)?.FirstOrDefault(offered.Contains);

    private static Dictionary<string, string> Group(params (string Token, string[] Wires)[] groups) =>
        groups.SelectMany(group => group.Wires.Select(wire => (wire, group.Token)))
            .ToDictionary(entry => entry.wire, entry => entry.Token, StringComparer.Ordinal);
}
