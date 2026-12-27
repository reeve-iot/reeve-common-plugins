using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.LgThinQ.Devices;

internal static class ThinQJson
{
    private const string Location = "location";
    private const string LocationName = "locationName";
    private const string Unit = "unit";
    private const string Error = "error";
    private const double SameValue = 0.001;

    public static JsonObject? Child(this JsonNode? node, string name) => (node as JsonObject)?[name] as JsonObject;

    public static JsonNode? Member(this JsonNode? node, string resource, string name) => node.Child(resource)?[name];

    public static string? Text(this JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static double? Number(this JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number
            && double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number)
            ? number
            : null;

    public static bool? Flag(this JsonNode? node) =>
        node?.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };

    public static JsonObject? AtLocation(this JsonNode? node, string location) =>
        node switch
        {
            JsonArray entries => entries.OfType<JsonObject>().FirstOrDefault(entry => LocationOf(entry) == location),
            JsonObject single when LocationOf(single) is null || LocationOf(single) == location => single,
            _ => null,
        };

    public static JsonObject? InUnit(this JsonNode? node, string unit) =>
        (node as JsonArray)?.OfType<JsonObject>().FirstOrDefault(entry => entry[Unit].Text() == unit);

    public static string? LocationOf(JsonObject entry) =>
        entry.Child(Location)?[LocationName].Text() ?? entry[LocationName].Text();

    public static bool Covers(JsonNode? reported, JsonNode? wanted) =>
        (reported, wanted) switch
        {
            (JsonObject known, JsonObject settings) => settings.All(entry => Covers(known[entry.Key], entry.Value)),
            (JsonArray entries, JsonArray several) => several.All(settings => Covers(entries, settings)),
            (JsonArray entries, JsonObject settings) => entries.Any(entry => Covers(entry, settings)),
            _ when wanted.Number() is { } number => reported.Number() is { } value && Math.Abs(value - number) < SameValue,
            _ => JsonNode.DeepEquals(reported, wanted),
        };

    public static JsonNode Merge(JsonNode state, JsonNode report)
    {
        var merged = Overlay(state, report);
        var reports = report is JsonArray several ? several.OfType<JsonObject>() : [.. new[] { report }.OfType<JsonObject>()];
        foreach (var reported in reports.Where(entry => !entry.ContainsKey(Error)))
        {
            (merged is JsonArray parts ? parts.OfType<JsonObject>().FirstOrDefault(part => Identity(part) == Identity(reported)) : merged as JsonObject)
                ?.Remove(Error);
        }

        return merged;
    }

    private static JsonNode Overlay(JsonNode state, JsonNode report) =>
        (state, report) switch
        {
            (JsonObject current, JsonObject changes) => OverlayObject(current, changes),
            (JsonArray current, JsonArray changes) when changes.All(HasIdentity) => OverlayEntries(current, changes),
            (JsonArray current, JsonObject change) when HasIdentity(change) => OverlayEntries(current, [change.DeepClone()]),
            (JsonObject current, JsonArray changes) when HasIdentity(current) && changes.All(HasIdentity) =>
                OverlayEntries([current.DeepClone()], changes),
            _ => report.DeepClone(),
        };

    private static JsonObject OverlayObject(JsonObject current, JsonObject changes)
    {
        var result = current.DeepClone().AsObject();
        foreach (var (name, change) in changes)
        {
            result[name] = change is not null && result[name] is { } existing ? Overlay(existing, change) : change?.DeepClone();
        }

        return result;
    }

    private static JsonArray OverlayEntries(JsonArray current, JsonArray changes)
    {
        var result = current.DeepClone().AsArray();
        foreach (var change in changes.OfType<JsonObject>())
        {
            var index = result.ToList().FindIndex(entry => entry is JsonObject known && Identity(known) == Identity(change));
            if (index < 0)
            {
                result.Add(change.DeepClone());
            }
            else
            {
                result[index] = OverlayObject(result[index]!.AsObject(), change);
            }
        }

        return result;
    }

    private static bool HasIdentity(JsonNode? entry) => entry is JsonObject known && Identity(known) is not null;

    private static string? Identity(JsonObject entry) => LocationOf(entry) ?? entry[Unit].Text();
}
