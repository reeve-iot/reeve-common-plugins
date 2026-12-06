using System.Text.Json;

namespace Reeve.Plugins.FrigateEvents.Frigate;

public sealed record FrigateTrackedObject(
    string Id, string Camera, string Label,
    double? Score, IReadOnlyList<string> CurrentZones, IReadOnlyList<string> EnteredZones,
    bool FalsePositive = false, string? Plate = null, double? PlateScore = null,
    DateTimeOffset? FrameTimeUtc = null)
{
    public string? Zone => CurrentZones.Count > 0 ? CurrentZones[0] : EnteredZones.Count > 0 ? EnteredZones[0] : null;
}

public sealed record FrigateEventMessage(string Type, FrigateTrackedObject After)
{
    /// <summary>The longest id, camera, label, plate or zone read from an event; longer ones are not genuine.</summary>
    public const int MaxTextLength = 128;

    /// <summary>The most zones read from either zone list of an event.</summary>
    public const int MaxZones = 32;

    public static FrigateEventMessage? Parse(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("after", out var after)
                || after.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()! : "update";

            var tracked = new FrigateTrackedObject(
                Text(after, "id") ?? string.Empty,
                Text(after, "camera") ?? string.Empty,
                Text(after, "label") ?? string.Empty,
                Number(after, "score") ?? Number(after, "top_score"),
                Strings(after, "current_zones"),
                Strings(after, "entered_zones"),
                Boolean(after, "false_positive"),
                Text(after, "recognized_license_plate") is { Length: <= MaxTextLength } plate ? plate : null,
                Number(after, "recognized_license_plate_score"),
                Instant(after, "frame_time"));

            return tracked.Id.Length is 0 or > MaxTextLength || tracked.Camera.Length is 0 or > MaxTextLength
                   || tracked.Label.Length > MaxTextLength || type.Length > MaxTextLength
                ? null
                : new FrigateEventMessage(type, tracked);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement parent, string name)
        => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static double? Number(JsonElement parent, string name)
        => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDouble() : null;

    private static DateTimeOffset? Instant(JsonElement parent, string name)
        => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var seconds) && seconds > 0
            && seconds < (DateTimeOffset.MaxValue - DateTimeOffset.UnixEpoch).TotalSeconds
                ? DateTimeOffset.UnixEpoch.AddTicks((long)(seconds * TimeSpan.TicksPerSecond))
                : null;

    private static bool Boolean(JsonElement parent, string name)
        => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static IReadOnlyList<string> Strings(JsonElement parent, string name)
        => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!).Where(zone => zone.Length <= MaxTextLength).Take(MaxZones).ToArray()
            : [];
}
