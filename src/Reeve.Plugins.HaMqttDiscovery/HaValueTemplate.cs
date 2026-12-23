using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed partial class HaValueTemplate
{
    private readonly bool _readsJson;
    private readonly IReadOnlyList<PathSegment> _path;
    private readonly IReadOnlyList<Filter> _filters;

    private HaValueTemplate(bool readsJson, IReadOnlyList<PathSegment> path, IReadOnlyList<Filter> filters)
    {
        _readsJson = readsJson;
        _path = path;
        _filters = filters;
    }

    /// <summary>The longest template, in characters, that is parsed; longer ones are refused unread.</summary>
    public const int MaxTemplateLength = 4096;

    private const int MatchTimeoutMilliseconds = 250;

    public static bool TryParse(string template, out HaValueTemplate? parsed)
    {
        parsed = null;
        if (template.Length > MaxTemplateLength)
            return false;
        try
        {
            return TryParseCore(template, out parsed);
        }
        catch (RegexMatchTimeoutException)
        {
            parsed = null;
            return false;
        }
    }

    private static bool TryParseCore(string template, out HaValueTemplate? parsed)
    {
        parsed = null;
        var match = TemplatePattern().Match(template.Trim());
        if (!match.Success)
            return false;

        var path = new List<PathSegment>();
        if (!TryParsePath(match.Groups["path"].Value, path))
            return false;

        var filters = new List<Filter>();
        if (!TryParseFilters(match.Groups["filters"].Value, filters))
            return false;

        parsed = new HaValueTemplate(match.Groups["root"].Value == "value_json", path, filters);
        return true;
    }

    private static bool TryParsePath(string pathText, List<PathSegment> path)
    {
        foreach (Match segment in SegmentPattern().Matches(pathText))
        {
            if (segment.Groups["name"].Success)
                path.Add(new PathSegment(segment.Groups["name"].Value, null));
            else if (segment.Groups["quoted"].Success)
                path.Add(new PathSegment(segment.Groups["quoted"].Value, null));
            else if (segment.Groups["dquoted"].Success)
                path.Add(new PathSegment(segment.Groups["dquoted"].Value, null));
            else if (int.TryParse(segment.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                path.Add(new PathSegment(null, index));
            else
                return false;
        }

        return true;
    }

    private static bool TryParseFilters(string filtersText, List<Filter> filters)
    {
        foreach (Match filter in FilterPattern().Matches(filtersText))
        {
            var name = filter.Groups["filter"].Value;
            var argument = filter.Groups["arg"].Success ? filter.Groups["arg"].Value.Trim() : null;
            double? numericArgument = null;
            if (!string.IsNullOrEmpty(argument))
            {
                if (!double.TryParse(argument, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    return false;
                numericArgument = number;
            }

            if (!TryAddFilter(name, argument, numericArgument, filters))
                return false;
        }

        return true;
    }

    private static bool TryAddFilter(string name, string? argument, double? numericArgument, List<Filter> filters)
    {
        switch (name)
        {
            case "is_defined" when argument is null:
                return true;
            case "float":
                filters.Add(new Filter(FilterKind.Float, numericArgument));
                return true;
            case "int":
                filters.Add(new Filter(FilterKind.Int, numericArgument));
                return true;
            case "round" when numericArgument is null || (numericArgument is >= 0 and <= 15 && numericArgument % 1 == 0):
                filters.Add(new Filter(FilterKind.Round, numericArgument));
                return true;
            default:
                return false;
        }
    }

    public bool TryRender(string payload, out string? value)
    {
        value = null;
        if (!_readsJson)
        {
            if (_path.Count > 0)
                return false;
            return ApplyFilters(payload.Trim(), null, out value);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            if (!TryWalkPath(document.RootElement, out var current))
                return false;

            if (current.ValueKind == JsonValueKind.Null)
                return false;

            return current.ValueKind == JsonValueKind.String
                ? ApplyFilters(current.GetString()!, null, out value)
                : ApplyFilters(null, current, out value);
        }
    }

    private bool TryWalkPath(JsonElement root, out JsonElement current)
    {
        current = root;
        foreach (var segment in _path)
        {
            if (segment.Name is { } name)
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current))
                    return false;
            }
            else if (current.ValueKind != JsonValueKind.Array || segment.Index >= current.GetArrayLength())
            {
                return false;
            }
            else
            {
                current = current[segment.Index!.Value];
            }
        }

        return true;
    }

    private bool ApplyFilters(string? text, JsonElement? element, out string? value)
    {
        value = null;
        if (_filters.Count == 0)
        {
            value = element is { } raw ? raw.GetRawText() : HaStateValues.Normalize(text!);
            return true;
        }

        var number = InitialNumber(text, element);

        foreach (var filter in _filters)
        {
            number = ApplyFilter(filter, number);

            if (number is null)
                return false;
        }

        value = number!.Value.ToString("R", CultureInfo.InvariantCulture);
        return true;
    }

    private static double? InitialNumber(string? text, JsonElement? element) =>
        element is { ValueKind: JsonValueKind.Number } numeric ? numeric.GetDouble()
            : text is not null && double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed
            : null;

    private static double? ApplyFilter(Filter filter, double? number)
    {
        switch (filter.Kind)
        {
            case FilterKind.Float:
                return number ?? filter.Argument;
            case FilterKind.Int:
                return number is { } toTruncate ? Math.Truncate(toTruncate) : filter.Argument;
            case FilterKind.Round:
                return number is { } toRound
                    ? Math.Round(toRound, (int)(filter.Argument ?? 0), MidpointRounding.AwayFromZero)
                    : number;
            default:
                return number;
        }
    }

    private sealed record PathSegment(string? Name, int? Index);

    private enum FilterKind { Float, Int, Round }

    private sealed record Filter(FilterKind Kind, double? Argument);

    [GeneratedRegex("""^\{\{\s*(?<root>value_json|value)(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[\s*(?:'[^']*'|"[^"]*"|[0-9]+)\s*\])*)\s*(?<filters>(?:\|\s*[a-z_]+(?:\s*\([^()]*\))?\s*)*)\}\}$""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex TemplatePattern();

    [GeneratedRegex("""\.(?<name>[A-Za-z_][A-Za-z0-9_]*)|\[\s*(?:'(?<quoted>[^']*)'|"(?<dquoted>[^"]*)"|(?<index>[0-9]+))\s*\]""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex SegmentPattern();

    [GeneratedRegex("""\|\s*(?<filter>[a-z_]+)\s*(?:\((?<arg>[^()]*)\))?""", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex FilterPattern();
}

internal static class HaStateValues
{
    public static string Text(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString()! : doc.RootElement.GetRawText();
        }
        catch (JsonException)
        {
            return json.Trim();
        }
    }

    public static string Normalize(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('[') || trimmed.StartsWith('"'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                return doc.RootElement.GetRawText();
            }
            catch (JsonException)
            {
            }
        }

        if (double.TryParse(trimmed, NumberStyles.Any, CultureInfo.InvariantCulture, out _))
            return trimmed;

        return JsonSerializer.Serialize(trimmed, HaJson.Default.String);
    }
}
