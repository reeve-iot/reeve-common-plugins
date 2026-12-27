using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Reeve.TestSelection;

public sealed class ProjectFile
{
    private static readonly string[] OwnDirectoryProperties = ["$(MSBuildThisFileDirectory)", "$(MSBuildProjectDirectory)"];

    private readonly string _directory;
    private readonly List<Regex> _linkedPaths;
    private readonly List<Regex> _references;

    private ProjectFile(string path, XDocument document)
    {
        Path = path;
        _directory = path[..(path.LastIndexOf('/') + 1)];
        _linkedPaths = [.. Values(document).SelectMany(Split).Select(WithoutOwnDirectory).Where(LeavesDirectory).Select(ToPattern)];
        _references = [.. Includes(document, "ProjectReference").SelectMany(Split).Select(WithoutOwnDirectory).Select(ToPattern)];
    }

    public string Path { get; }

    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);

    public static ProjectFile Read(string root, string path)
    {
        var document = XDocument.Load(System.IO.Path.Combine(root, path));
        var unresolved = Includes(document).SelectMany(Split).Select(WithoutOwnDirectory)
            .FirstOrDefault(value => value.StartsWith("$(", StringComparison.Ordinal) && value.Contains('/'));
        if (unresolved is not null)
        {
            throw new SelectionException(
                $"{path} includes '{unresolved}', and only MSBuild knows where that is. Write the path relative to the project.");
        }

        return new ProjectFile(path, document);
    }

    public bool Uses(string file) =>
        file.StartsWith(_directory, StringComparison.Ordinal) || _linkedPaths.Any(pattern => pattern.IsMatch(file));

    public bool References(ProjectFile other) => _references.Any(pattern => pattern.IsMatch(other.Path));

    private static IEnumerable<string> Values(XDocument document) =>
        document.Descendants().Attributes().Select(attribute => attribute.Value)
            .Concat(document.DescendantNodes().OfType<XText>().Select(text => text.Value));

    private static IEnumerable<string> Includes(XDocument document, string? item = null) =>
        document.Descendants().Where(element => item is null || element.Name.LocalName == item)
            .Attributes("Include").Select(attribute => attribute.Value);

    private static IEnumerable<string> Split(string value) =>
        value.Replace('\\', '/').Split([';', '\'', '"'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string WithoutOwnDirectory(string value)
    {
        var property = OwnDirectoryProperties.FirstOrDefault(name => value.StartsWith(name, StringComparison.Ordinal));
        return property is null ? value : value[property.Length..].TrimStart('/');
    }

    private static bool LeavesDirectory(string value) => value.Split('/').Contains("..");

    private Regex ToPattern(string value)
    {
        var known = value.IndexOfAny(['$', '%']);
        var segments = new List<string>();
        foreach (var segment in (_directory + (known < 0 ? value : value[..known])).Split('/'))
        {
            if (segment == ".." && segments.Count > 0 && segments[^1] != "..")
            {
                segments.RemoveAt(segments.Count - 1);
            }
            else if (segment != ".")
            {
                segments.Add(segment);
            }
        }

        var path = string.Join('/', segments);
        var pattern = Regex.Escape(path)
            .Replace(@"\*\*/", "(?:.*/)?", StringComparison.Ordinal)
            .Replace(@"\*\*", ".*", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal)
            .Replace(@"\?", "[^/]", StringComparison.Ordinal);
        return new Regex($"^{pattern}{(known < 0 && !path.EndsWith('/') ? "$" : string.Empty)}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }
}
