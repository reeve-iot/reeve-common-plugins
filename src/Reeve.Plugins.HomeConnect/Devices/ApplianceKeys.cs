using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Reeve.Plugins.HomeConnect.Devices;

internal static partial class ApplianceKeys
{
    public const string OperationState = "BSH.Common.Status.OperationState";
    public const string DoorState = "BSH.Common.Status.DoorState";
    public const string RemoteControlActive = "BSH.Common.Status.RemoteControlActive";
    public const string RemoteStartAllowed = "BSH.Common.Status.RemoteControlStartAllowed";
    public const string CompartmentDoorPrefix = "Refrigeration.Common.Status.Door.";
    public const string CavityTemperature = "Cooking.Oven.Status.CurrentCavityTemperature";

    public const string PowerState = "BSH.Common.Setting.PowerState";
    public const string PowerOn = "BSH.Common.EnumType.PowerState.On";
    public const string PowerOff = "BSH.Common.EnumType.PowerState.Off";
    public const string PowerStandby = "BSH.Common.EnumType.PowerState.Standby";

    public static bool IsEvent(string key) => key.Contains(".Event.", StringComparison.Ordinal);

    public const string ActiveProgram = "BSH.Common.Root.ActiveProgram";
    public const string SelectedProgram = "BSH.Common.Root.SelectedProgram";
    public const string BaseProgram = "BSH.Common.Option.BaseProgram";
    public const string FavoritePrefix = "BSH.Common.Program.Favorite.";
    public const string RemainingTime = "BSH.Common.Option.RemainingProgramTime";
    public const string ElapsedTime = "BSH.Common.Option.ElapsedProgramTime";
    public const string Progress = "BSH.Common.Option.ProgramProgress";
    public const string AutoCounting = ".AutoCounting";
    public const string OvenSetpoint = "Cooking.Oven.Option.SetpointTemperature";

    public const string PauseCommand = "BSH.Common.Command.PauseProgram";
    public const string ResumeCommand = "BSH.Common.Command.ResumeProgram";

    public const string AirSetpoint = "HeatingVentilationAirConditioning.AirConditioner.Option.SetpointTemperature";
    public const string AirFanMode = "HeatingVentilationAirConditioning.AirConditioner.Option.FanSpeedMode";
    public const string AirFanAutomatic = "HeatingVentilationAirConditioning.AirConditioner.EnumType.FanSpeedMode.Automatic";
    public const string AirProgramPrefix = "HeatingVentilationAirConditioning.AirConditioner.Program.";

    public const string AirConditioner = "AirConditioner";

    public static readonly string[] ProgressKeys = [ElapsedTime, Progress, RemainingTime];

    public static readonly FrozenSet<string> TypesWithPrograms = FrozenSet.Create(StringComparer.Ordinal,
        AirConditioner, "CleaningRobot", "CoffeeMaker", "Dishwasher", "Dryer", "Hood", "Microwave", "Oven",
        "WarmingDrawer", "Washer", "WasherDryer");

    public static readonly FrozenSet<string> TypesWithRemainingTime = FrozenSet.Create(StringComparer.Ordinal,
        "CoffeeMaker", "CookProcessor", "Dishwasher", "Dryer", "Microwave", "Hood", "Oven", "Washer", "WasherDryer");

    public static string LastSegment(string key) => key[(key.LastIndexOf('.') + 1)..];

    public static string Token(string vendorValue) => WordStart().Replace(LastSegment(vendorValue), "_").ToLowerInvariant();

    public static string? ProgramToken(string programKey)
    {
        const string marker = ".Program.";
        var start = programKey.IndexOf(marker, StringComparison.Ordinal);
        return start < 0 || programKey.StartsWith(FavoritePrefix, StringComparison.Ordinal)
            ? null
            : string.Join('_', programKey[(start + marker.Length)..].Split('.').Select(Token));
    }

    public static string Words(string key)
    {
        var words = WordStart().Replace(LastSegment(key), " ").ToLowerInvariant();
        return words.Length == 0 ? key : char.ToUpperInvariant(words[0]) + words[1..];
    }

    public static bool IsPhase(string key) => key.EndsWith(".Option.ProcessPhase", StringComparison.Ordinal);

    public static bool IsKey(string? text) => text is not null && KeyForm().IsMatch(text);

    [GeneratedRegex(@"(?<!^)(?=[A-Z])|(?=\d)(?<=\D)")]
    private static partial Regex WordStart();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9]*(\.[A-Za-z0-9]+)+\z")]
    private static partial Regex KeyForm();
}
