using System.Text;
using System.Text.RegularExpressions;

namespace Reeve.Plugins.HaMqttDiscovery;

public sealed partial class HaCommandTemplate
{
    private readonly IReadOnlyList<Part> _parts;

    private HaCommandTemplate(IReadOnlyList<Part> parts) => _parts = parts;

    private const int MatchTimeoutMilliseconds = 250;

    /// <summary>The variable that holds the code of a lock. Reeve has no code to send, so it renders as nothing.</summary>
    public const string CodeVariable = "code";

    public static bool TryParse(string template, out HaCommandTemplate? parsed) =>
        TryParse(template, ["value"], out parsed);

    public static bool TryParse(string template, IReadOnlyCollection<string> variables, out HaCommandTemplate? parsed)
    {
        parsed = null;
        if (template.Length > HaValueTemplate.MaxTemplateLength)
            return false;
        try
        {
            return TryParseCore(template, variables, out parsed);
        }
        catch (RegexMatchTimeoutException)
        {
            parsed = null;
            return false;
        }
    }

    private static bool TryParseCore(string template, IReadOnlyCollection<string> variables, out HaCommandTemplate? parsed)
    {
        parsed = null;
        if (template.Contains("{%", StringComparison.Ordinal) || template.Contains("{#", StringComparison.Ordinal))
            return false;

        var parts = new List<Part>();
        var position = 0;
        foreach (Match expression in ExpressionPattern().Matches(template))
        {
            if (!TryLiteral(template[position..expression.Index], parts))
                return false;
            var placeholder = PlaceholderPattern().Match(expression.Value);
            var variable = placeholder.Groups["variable"].Value;
            if (!placeholder.Success || !variables.Contains(variable))
                return false;
            position = expression.Index + expression.Length;
            if (variable == CodeVariable)
                continue;
            HaValueTemplate? filters = null;
            var numericFilters = DefaultFilterPattern().Replace(placeholder.Groups["filters"].Value, string.Empty).Trim();
            if (numericFilters.Length > 0 && !HaValueTemplate.TryParse($"{{{{ value {numericFilters} }}}}", out filters))
                return false;
            parts.Add(new Part(null, filters));
        }

        if (!TryLiteral(template[position..], parts))
            return false;
        parsed = new HaCommandTemplate(parts);
        return true;
    }

    public bool TryRender(string value, out string rendered)
    {
        var builder = new StringBuilder();
        foreach (var part in _parts)
        {
            if (part.Literal is { } literal)
                builder.Append(literal);
            else if (part.Filters is null)
                builder.Append(value);
            else if (part.Filters.TryRender(value, out var filtered) && filtered is not null)
                builder.Append(filtered);
            else
            {
                rendered = string.Empty;
                return false;
            }
        }

        rendered = builder.ToString().Trim();
        return true;
    }

    private static bool TryLiteral(string text, List<Part> parts)
    {
        if (text.Contains("{{", StringComparison.Ordinal) || text.Contains("}}", StringComparison.Ordinal))
            return false;
        if (text.Length > 0)
            parts.Add(new Part(text, null));
        return true;
    }

    private sealed record Part(string? Literal, HaValueTemplate? Filters);

    [GeneratedRegex(@"\{\{.*?\}\}", RegexOptions.Singleline, MatchTimeoutMilliseconds)]
    private static partial Regex ExpressionPattern();

    [GeneratedRegex(@"\|\s*default\s*\(\s*(?:'[^']*'|""[^""]*""|-?[0-9]+(?:\.[0-9]+)?|None|none)?\s*\)\s*", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex DefaultFilterPattern();

    [GeneratedRegex(@"^\{\{\s*(?<variable>[a-z_]+)\s*(?<filters>\|[^{}]*)?\}\}$", RegexOptions.None, MatchTimeoutMilliseconds)]
    private static partial Regex PlaceholderPattern();
}
