using System.Text.Json.Nodes;

namespace Reeve.Plugins.LgThinQ.Devices;

internal sealed record ThinQRange(double Min, double Max, double Step)
{
    public IReadOnlyList<double> Except { get; init; } = [];

    public double? Snap(double value)
    {
        if (!double.IsFinite(value) || value < Min || value > Max)
        {
            return null;
        }

        var snapped = Min + (Math.Round((value - Min) / Step, MidpointRounding.AwayFromZero) * Step);
        snapped = snapped > Max ? snapped - Step : snapped;
        return Except.Contains(snapped) ? null : snapped;
    }

    public static JsonNode Wire(double value) =>
        double.IsInteger(value) ? JsonValue.Create((long)value) : JsonValue.Create(value);
}

internal sealed record ThinQProperty(
    string Resource, string Name, bool Readable, bool Writable,
    IReadOnlyList<string> ReadValues, IReadOnlyList<string> WriteValues, ThinQRange? ReadRange, ThinQRange? WriteRange)
{
    public bool TakesFlag { get; init; }

    public JsonObject Payload(JsonNode value) => new() { [Resource] = new JsonObject { [Name] = value } };
}

internal static class ThinQProfile
{
    private const string Read = "r";
    private const string Write = "w";

    public static ThinQProperty? Find(JsonNode? properties, string resource, string name) =>
        FindIn(properties.Child(resource), resource, name);

    public static ThinQProperty? FindIn(JsonObject? holder, string resource, string name)
    {
        if (holder?[name] is not { } node)
        {
            return null;
        }

        if (node is not JsonObject description)
        {
            return new ThinQProperty(resource, name, true, false, [], [], null, null);
        }

        var modes = (description["mode"] as JsonArray)?.Select(mode => mode.Text()).ToList() ?? [];
        var values = description["value"];
        return new ThinQProperty(
            resource, name, modes.Contains(Read), modes.Contains(Write),
            Values(values, Read), Values(values, Write), Range(values, Read), Range(values, Write))
        {
            TakesFlag = description["type"].Text() == "boolean" && modes.Contains(Write),
        };
    }

    private static List<string> Values(JsonNode? values, string mode) =>
        ((values as JsonObject)?[mode] as JsonArray)?.Select(value => value.Text()).OfType<string>().Distinct().ToList() ?? [];

    private static ThinQRange? Range(JsonNode? values, string mode)
    {
        var range = values.Child(mode);
        return range?["min"].Number() is { } min && range["max"].Number() is { } max && min < max
            ? new ThinQRange(min, max, range["step"].Number() is { } step and > 0 ? step : 1)
            {
                Except = (range["except"] as JsonArray)?.Select(value => value.Number()).OfType<double>().ToList() ?? [],
            }
            : null;
    }
}
