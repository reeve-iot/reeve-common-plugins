using System.Diagnostics;
using System.Text.Json;
using Reeve.TestSelection;

try
{
    var repository = new Repository(Directory.GetCurrentDirectory());
    var selection = args switch
    {
        ["all", var reason] => repository.All(reason),
        ["plugin", var pluginTypeId] => repository.Plugin(pluginTypeId),
        ["changed", var commit] => repository.Changed(ChangedSince(commit)),
        _ => throw new SelectionException("Usage: all <reason> | plugin <pluginTypeId> | changed <commit>"),
    };

    Append("GITHUB_OUTPUT",
    [
        $"everything={(selection.Everything is null ? "false" : "true")}",
        $"projects={JsonSerializer.Serialize(selection.Projects.Keys)}",
        $"unit-tests={string.Join(' ', selection.UnitTests)}",
        $"docker-suites={string.Join(' ', selection.DockerSuites)}",
    ]);
    Append("GITHUB_STEP_SUMMARY", Report(selection));
    return 0;
}
catch (SelectionException refusal)
{
    Console.WriteLine($"::error::{refusal.Message}");
    return 1;
}

static IEnumerable<string> Report(Selection selection)
{
    if (selection.Everything is not null)
    {
        return ["### Every test runs", string.Empty, $"{selection.Everything}."];
    }

    if (selection.Projects.Count == 0)
    {
        return ["### No test runs", string.Empty, "Nothing changed that a test covers."];
    }

    return
    [
        "### Selected projects", string.Empty, "| Project | Why |", "|---|---|",
        .. selection.Projects.Select(project => $"| {Path.GetFileNameWithoutExtension(project.Key)} | {project.Value} |"),
    ];
}

static void Append(string variable, IEnumerable<string> lines)
{
    var written = lines.ToList();
    written.ForEach(Console.WriteLine);
    if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } file)
    {
        File.AppendAllLines(file, written);
    }
}

static string[] ChangedSince(string commit)
{
    var start = new ProcessStartInfo("git", ["diff", "--name-only", "--no-renames", "-z", commit, "HEAD"])
    {
        RedirectStandardOutput = true,
    };
    using var git = Process.Start(start) ?? throw new SelectionException("git did not start.");
    var files = git.StandardOutput.ReadToEnd();
    git.WaitForExit();
    return git.ExitCode == 0
        ? files.Split('\0', StringSplitOptions.RemoveEmptyEntries)
        : throw new SelectionException($"git could not compare {commit} with HEAD.");
}
