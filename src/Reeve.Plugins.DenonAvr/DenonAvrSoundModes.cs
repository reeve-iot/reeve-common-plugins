namespace Reeve.Plugins.DenonAvr;

internal static class DenonAvrSoundModes
{
    public const string AllZoneStereo = "ALL ZONE STEREO";

    private static readonly Dictionary<string, string> ModeByReported = DenonAvrSoundModeTable.Rows
        .SelectMany(row => row.Reported.Select(reported => (reported, row.Mode)))
        .GroupBy(pair => pair.reported, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.First().Mode, StringComparer.Ordinal);

    private static readonly (string Fragment, string Mode)[] Families =
    [
        ("DTS", "DTS SURROUND"),
        ("DOLBY", "DOLBY DIGITAL"),
        ("MUSIC", "MUSIC"),
        ("AURO", "AURO3D"),
        ("MOVIE", "MOVIE"),
        ("CINEMA", "MOVIE"),
    ];

    private static readonly string[] UnverifiableModes = ["AUTO", "STANDARD", "MOVIE", "MUSIC", "GAME", AllZoneStereo];

    private static readonly Dictionary<string, string[]> FamilyWords = new(StringComparer.Ordinal)
    {
        ["DOLBY DIGITAL"] = ["DOLBY", "DSUR"],
        ["DTS SURROUND"] = ["DTS", "NEURAL:X", "NERUAL:X", "NEO:", "VIRTUAL:X"],
        ["VIRTUAL"] = ["VIRTUAL"],
        ["DIRECT"] = ["DIRECT"],
        ["PURE DIRECT"] = ["PURE"],
    };

    public static IReadOnlyList<string> Selectable { get; } = DenonAvrSoundModeTable.Rows.Select(row => row.Mode).ToArray();

    public static string? Normalize(string? reported)
    {
        if (reported is null) return null;
        var words = reported.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? null : string.Join(' ', words);
    }

    public static string? Match(string? reported)
    {
        if (Normalize(reported) is not { } normalized) return null;
        var upper = normalized.ToUpperInvariant();
        if (ModeByReported.TryGetValue(upper, out var mode)) return mode;
        foreach (var (fragment, family) in Families)
            if (upper.Contains(fragment, StringComparison.Ordinal)) return family;
        return upper;
    }

    public static bool CanBeVerified(string mode) => !UnverifiableModes.Contains(mode, StringComparer.Ordinal);

    public static bool Names(string mode, string? reported) =>
        Normalize(reported) is { } now
        && (Match(now) == mode
            || (FamilyWords.TryGetValue(mode, out var words)
                && words.Any(word => now.Contains(word, StringComparison.OrdinalIgnoreCase))));

    public static bool Changed(string? before, string? after) =>
        Normalize(after) is { } now && !now.Equals(Normalize(before), StringComparison.OrdinalIgnoreCase);
}
