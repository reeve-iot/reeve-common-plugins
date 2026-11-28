namespace Reeve.Plugins.Ntfy;

internal sealed record NtfyMessage(
    string Topic,
    string Message,
    string? Title = null,
    int? Priority = null,
    IReadOnlyList<string>? Tags = null,
    string? Click = null);

internal sealed record NtfyPublishResult(bool Success, string? MessageId, string? Error)
{
    public static NtfyPublishResult Ok(string? messageId) => new(true, messageId, null);
    public static NtfyPublishResult Failed(string error) => new(false, null, error);
}

internal static class NtfyPriority
{
    public const int Min = 1;
    public const int Default = 3;
    public const int High = 4;
    public const int Urgent = 5;

    private static readonly Dictionary<string, int> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["min"] = 1,
        ["low"] = 2,
        ["default"] = 3,
        ["high"] = 4,
        ["max"] = 5,
        ["urgent"] = 5,
    };

    public static (int Priority, string? Tag) ForLevel(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "info" => (Default, "information_source"),
        "warning" => (High, "warning"),
        "error" or "critical" => (Urgent, "rotating_light"),
        _ => (Default, null),
    };

    public static bool TryParse(object? value, out int? priority)
    {
        priority = null;
        if (value is null)
            return true;
        if (value is not string raw)
            return false;

        var text = raw.Trim();
        if (text.Length == 0)
            return true;
        if (int.TryParse(text, out var number))
            return InRange(number, out priority);
        if (Names.TryGetValue(text, out var named))
        {
            priority = named;
            return true;
        }

        return false;
    }

    private static bool InRange(int value, out int? priority)
    {
        priority = value is >= Min and <= Urgent ? value : null;
        return priority is not null;
    }
}
