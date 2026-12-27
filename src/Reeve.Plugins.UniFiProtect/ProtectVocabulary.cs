namespace Reeve.Plugins.UniFiProtect;

internal static class ProtectVocabulary
{
    public const int MinLedLevel = 1;
    public const int MaxLedLevel = 6;

    private static readonly Dictionary<string, string> ObjectClasses = new(StringComparer.Ordinal)
    {
        ["person"] = "person",
        ["vehicle"] = "vehicle",
        ["package"] = "package",
        ["animal"] = "animal",
        ["face"] = "face",
        ["licensePlate"] = "license_plate",
    };

    private static readonly Dictionary<string, string> SoundClasses = new(StringComparer.Ordinal)
    {
        ["alrmSmoke"] = "smoke_detector",
        ["alrmCmonx"] = "co_alarm",
        ["alrmSiren"] = "siren",
        ["alrmBabyCry"] = "crying",
        ["alrmSpeak"] = "speech",
        ["alrmBark"] = "bark",
        ["alrmBurglar"] = "burglar_alarm",
        ["alrmCarHorn"] = "car_horn",
        ["alrmGlassBreak"] = "glass_break",
    };

    public static string? ObjectClass(string smartDetectType) => ObjectClasses.GetValueOrDefault(smartDetectType);

    public static string? SoundClass(string smartDetectAudioType) => SoundClasses.GetValueOrDefault(smartDetectAudioType);

    public static int LedLevelToPercent(double ledLevel)
        => (int)Math.Round(Math.Clamp(ledLevel, MinLedLevel, MaxLedLevel) * 100 / MaxLedLevel, MidpointRounding.AwayFromZero);

    public static int PercentToLedLevel(double percent)
        => (int)Math.Clamp(Math.Round(percent * MaxLedLevel / 100, MidpointRounding.AwayFromZero), MinLedLevel, MaxLedLevel);
}
