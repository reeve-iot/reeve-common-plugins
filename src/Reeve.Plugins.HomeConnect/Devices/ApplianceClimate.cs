using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Devices;

internal static class ApplianceClimate
{
    private static readonly Dictionary<string, string> ModeOfProgram = new(StringComparer.Ordinal)
    {
        [ApplianceKeys.AirProgramPrefix + "Auto"] = ClimateModeTokens.Auto,
        [ApplianceKeys.AirProgramPrefix + "Cool"] = ClimateModeTokens.Cool,
        [ApplianceKeys.AirProgramPrefix + "Dry"] = ClimateModeTokens.Dry,
        [ApplianceKeys.AirProgramPrefix + "Fan"] = ClimateModeTokens.FanOnly,
        [ApplianceKeys.AirProgramPrefix + "Heat"] = ClimateModeTokens.Heat,
    };

    public static bool Is(ApplianceSnapshot snapshot) => snapshot.Info.Type == ApplianceKeys.AirConditioner;

    public static string? ProgramOf(string mode) => mode switch
    {
        ClimateModeTokens.Auto => ApplianceKeys.AirProgramPrefix + "Auto",
        ClimateModeTokens.Cool => ApplianceKeys.AirProgramPrefix + "Cool",
        ClimateModeTokens.Dry => ApplianceKeys.AirProgramPrefix + "Dry",
        ClimateModeTokens.FanOnly => ApplianceKeys.AirProgramPrefix + "Fan",
        ClimateModeTokens.Heat => ApplianceKeys.AirProgramPrefix + "Heat",
        _ => null,
    };

    public static IReadOnlyList<string> Modes(ApplianceSnapshot snapshot)
    {
        var modes = snapshot.Programs.Where(program => program.CanStart)
            .Select(program => ModeOfProgram.GetValueOrDefault(program.Key)).OfType<string>().ToList();
        if (snapshot.Settings.ContainsKey(ApplianceKeys.PowerState))
        {
            modes.Add(ClimateModeTokens.SystemOff);
        }

        return modes;
    }

    public static TypedDiscoveredDevice Declare(ApplianceSnapshot snapshot)
    {
        var modes = Modes(snapshot);
        var setpoint = snapshot.Options.GetValueOrDefault(ApplianceKeys.AirSetpoint);
        var fan = snapshot.Options.GetValueOrDefault(ApplianceKeys.AirFanMode);
        return new DiscoveredClimateDevice(
            snapshot.Info.Id, snapshot.Info.Name, SourceTopic: null,
            TargetTemperature: setpoint is null
                ? null
                : new DiscoveredNumericFeature(
                    "climate.targetTemperature", "Target temperature", IsControllable: true,
                    ApplianceTemperatures.ToCelsius(setpoint.Limits?.Min, setpoint.Unit),
                    ApplianceTemperatures.ToCelsius(setpoint.Limits?.Max, setpoint.Unit),
                    setpoint.Unit == "°C" ? setpoint.Limits?.Step : null),
            Mode: modes.Count == 0 ? null : new DiscoveredEnumFeature("climate.mode", "Mode", IsControllable: true, modes),
            FanMode: fan?.Limits?.Allowed.Contains(ApplianceKeys.AirFanAutomatic) is true
                ? new DiscoveredEnumFeature("climate.fanMode", "Fan mode", IsControllable: true, [ClimateFanModeTokens.Auto])
                : null,
            UnmappedProperties: ApplianceProperties.Declare(snapshot));
    }

    public static CanonicalDevice State(ApplianceSnapshot snapshot, DateTimeOffset now)
    {
        var power = snapshot.Settings.GetValueOrDefault(ApplianceKeys.PowerState)?.Text;
        var setpoint = snapshot.Events.GetValueOrDefault(ApplianceKeys.AirSetpoint);
        return new ClimateDevice(
            Guid.Empty, snapshot.Info.Id, snapshot.Info.Name, snapshot.Online, now,
            TargetTemperature: ApplianceTemperatures.ToCelsius(setpoint?.Number, SetpointUnit(snapshot)),
            Mode: power is not null && power != ApplianceKeys.PowerOn
                ? ClimateModeTokens.SystemOff
                : snapshot.ActiveProgram is { } program ? ModeOfProgram.GetValueOrDefault(program) : null,
            FanMode: snapshot.Events.GetValueOrDefault(ApplianceKeys.AirFanMode)?.Text == ApplianceKeys.AirFanAutomatic
                ? ClimateFanModeTokens.Auto
                : null,
            UnmappedProperties: ApplianceProperties.Read(snapshot));
    }

    public static string SetpointUnit(ApplianceSnapshot snapshot)
        => snapshot.Options.GetValueOrDefault(ApplianceKeys.AirSetpoint)?.Unit
           ?? snapshot.Events.GetValueOrDefault(ApplianceKeys.AirSetpoint)?.Unit
           ?? "°C";
}
