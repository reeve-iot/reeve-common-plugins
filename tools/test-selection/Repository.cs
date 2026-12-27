using System.Text.Json;

namespace Reeve.TestSelection;

public sealed class Repository
{
    private static readonly string[] ProjectFolders = ["src", "tests"];
    private static readonly string[] FilesAboutNoTest = ["LICENSE", "renovate.json", ".coderabbit.yaml", ".gitignore"];

    private readonly string _root;
    private readonly List<ProjectFile> _projects;

    public Repository(string root)
    {
        _root = root;
        var shared = Files("*.props").Concat(Files("*.targets")).FirstOrDefault();
        if (shared is not null)
        {
            throw new SelectionException(
                $"{shared} can add files to a project that its project file does not name. Keep build files in the root or under tools/.");
        }

        _projects = [.. Files("*.csproj").Select(path => ProjectFile.Read(root, path))];
    }

    public Selection Changed(IEnumerable<string> files)
    {
        var seeds = new List<(ProjectFile Project, string Reason)>();
        foreach (var file in files.Where(file => !IsAboutNoTest(file)))
        {
            var users = IsInProjectFolder(file) ? _projects.Where(project => project.Uses(file)).ToList() : [];
            if (users.Count == 0)
            {
                return new Selection($"{file} belongs to no project", new Dictionary<string, string>());
            }

            seeds.AddRange(users.Select(project => (project, $"{file} changed")));
        }

        return WithDependents(seeds);
    }

    public Selection Plugin(string pluginTypeId)
    {
        var manifest = Files("reeve-plugin.json").FirstOrDefault(path => PluginTypeId(path) == pluginTypeId)
            ?? throw new SelectionException($"No plugin has the pluginTypeId '{pluginTypeId}'.");
        var plugin = _projects.Where(project => project.Uses(manifest) && project.Path.StartsWith("src/", StringComparison.Ordinal));
        var selection = WithDependents(plugin.Select(project => (project, $"{pluginTypeId} is released")));
        return selection.UnitTests.Any()
            ? selection
            : throw new SelectionException($"No unit test project references the plugin '{pluginTypeId}'. Add one under tests/.");
    }

    private static bool IsAboutNoTest(string file) =>
        file.StartsWith("docs/", StringComparison.Ordinal)
        || FilesAboutNoTest.Contains(file)
        || (!file.Contains('/') && file.EndsWith(".md", StringComparison.Ordinal));

    private static bool IsInProjectFolder(string file) =>
        ProjectFolders.Any(folder => file.StartsWith(folder + "/", StringComparison.Ordinal));

    private Selection WithDependents(IEnumerable<(ProjectFile Project, string Reason)> seeds)
    {
        var selected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var pending = new Queue<(ProjectFile Project, string Reason)>(seeds);
        while (pending.TryDequeue(out var next))
        {
            if (!selected.TryAdd(next.Project.Path, next.Reason))
            {
                continue;
            }

            foreach (var dependent in _projects.Where(project => project.References(next.Project)))
            {
                pending.Enqueue((dependent, $"references {next.Project.Name}, {next.Reason}"));
            }
        }

        return new Selection(null, selected);
    }

    private IEnumerable<string> Files(string pattern) =>
        ProjectFolders.Select(folder => Path.Combine(_root, folder)).Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories))
            .Select(path => Path.GetRelativePath(_root, path).Replace('\\', '/'))
            .Where(path => !path.Split('/').Any(segment => segment is "bin" or "obj"))
            .Order(StringComparer.Ordinal);

    private string? PluginTypeId(string manifest)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, manifest)));
        return document.RootElement.TryGetProperty("pluginTypeId", out var id) ? id.GetString() : null;
    }
}
