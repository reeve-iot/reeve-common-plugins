using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.HaMqttDiscovery;

internal static class HaMqttCanonicalMaps
{
    private const string HeatCoolMode = "heat_cool";

    public static readonly ValueMap<string> ClimateMode = EnumTokenMap
        .Validated(ClimateModeTokens.All)
        .Map("off", ClimateModeTokens.SystemOff)
        .Map("OFF", ClimateModeTokens.SystemOff)
        .Map("Off", ClimateModeTokens.SystemOff)
        .Map("heat", ClimateModeTokens.Heat)
        .Map("HEAT", ClimateModeTokens.Heat)
        .Map("Heat", ClimateModeTokens.Heat)
        .Map("cool", ClimateModeTokens.Cool)
        .Map("COOL", ClimateModeTokens.Cool)
        .Map("Cool", ClimateModeTokens.Cool)
        .Map("auto", ClimateModeTokens.Auto)
        .Map("AUTO", ClimateModeTokens.Auto)
        .Map("Auto", ClimateModeTokens.Auto)
        .Map(HeatCoolMode, ClimateModeTokens.Auto)
        .Map("dry", ClimateModeTokens.Dry)
        .Map("DRY", ClimateModeTokens.Dry)
        .Map("Dry", ClimateModeTokens.Dry)
        .Map("fan_only", ClimateModeTokens.FanOnly)
        .Map("FAN_ONLY", ClimateModeTokens.FanOnly)
        .Build();

    /// <summary>
    /// The payload that stands for automatic mode on a thermostat that offers <c>heat_cool</c> and no <c>auto</c>.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? AutoModePayload(IReadOnlyList<string>? modes) =>
        modes is not null && modes.Contains(HeatCoolMode) && !modes.Contains(ClimateModeTokens.Auto, StringComparer.OrdinalIgnoreCase)
            ? new Dictionary<string, string>(StringComparer.Ordinal) { [ClimateModeTokens.Auto] = HeatCoolMode }
            : null;

    public static readonly ValueMap<string> AlarmState = IdentityMap(AlarmControlPanelStateTokens.All);

    public static readonly ValueMap<string> VacuumActivity = IdentityMap(VacuumActivityTokens.All);

    private static ValueMap<string> IdentityMap(IReadOnlyList<string> tokens)
    {
        var builder = EnumTokenMap.Validated(tokens);
        foreach (var token in tokens)
            builder.Map(token, token);
        return builder.Build();
    }

    public static readonly ValueMap<string> FanMode = EnumTokenMap
        .Validated(FanModeTokens.All)
        .Map("off", FanModeTokens.Stopped)
        .Map("OFF", FanModeTokens.Stopped)
        .Map("Off", FanModeTokens.Stopped)
        .Map("stopped", FanModeTokens.Stopped)
        .Map("low", FanModeTokens.Low)
        .Map("LOW", FanModeTokens.Low)
        .Map("Low", FanModeTokens.Low)
        .Map("medium", FanModeTokens.Medium)
        .Map("MEDIUM", FanModeTokens.Medium)
        .Map("Medium", FanModeTokens.Medium)
        .Map("high", FanModeTokens.High)
        .Map("HIGH", FanModeTokens.High)
        .Map("High", FanModeTokens.High)
        .Map("auto", FanModeTokens.Auto)
        .Map("AUTO", FanModeTokens.Auto)
        .Map("Auto", FanModeTokens.Auto)
        .Build();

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

    public static ValueMap<string> BuildLockStateMap(IReadOnlyCollection<string> allowedValues)
    {
        var tokens = allowedValues as IReadOnlyList<string> ?? allowedValues.ToList();
        var builder = EnumTokenMap.Validated(LockStateTokens.All);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        AddSlot(builder, seen, tokens, 0, LockStateTokens.Locked, "LOCK", "LOCKED", "locked");
        AddSlot(builder, seen, tokens, 1, LockStateTokens.Unlocked, "UNLOCK", "UNLOCKED", "unlocked");
        AddSlot(builder, seen, tokens, 2, LockStateTokens.Jammed, "JAMMED", "jammed");

        return builder.Build();
    }

    public static ValueMap<string> BuildCoverStateMap(IReadOnlyCollection<string> allowedValues)
    {
        var tokens = allowedValues as IReadOnlyList<string> ?? allowedValues.ToList();
        var builder = EnumTokenMap.Validated(CoverStateTokens.All);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        AddSlot(builder, seen, tokens, 0, CoverStateTokens.Open, "OPEN", "open", "opening");
        AddSlot(builder, seen, tokens, 1, CoverStateTokens.Close, "CLOSE", "closed", "closing");
        AddSlot(builder, seen, tokens, 2, CoverStateTokens.Stop, "STOP", "stopped");

        return builder.Build();
    }

    private static void AddSlot(
        EnumTokenMap.Builder builder, HashSet<string> seen, IReadOnlyList<string> tokens, int slot, string canonicalToken, params string[] defaults)
    {
        void TryAdd(string? vendorToken)
        {
            if (string.IsNullOrWhiteSpace(vendorToken)) return;
            var trimmed = vendorToken.Trim();
            if (seen.Add(trimmed))
            {
                builder.Map(trimmed, canonicalToken);
            }
        }

        if (slot < tokens.Count)
        {
            TryAdd(tokens[slot]);
        }

        foreach (var def in defaults)
        {
            TryAdd(def);
        }
    }
}
