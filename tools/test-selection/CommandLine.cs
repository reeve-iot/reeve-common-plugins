using System.Text.Json;

namespace Reeve.TestSelection;

public sealed class CommandLine(string root, TextWriter log)
{
    public string? OutputFile { get; init; }

    public string? SummaryFile { get; init; }

    public int Run(string[] args, TextReader changedFiles)
    {
        try
        {
            var repository = new Repository(root);
            var selection = args switch
            {
                ["plugin", var pluginTypeId] => repository.Plugin(pluginTypeId),
                ["changed"] => repository.Changed(changedFiles.ReadToEnd().Split('\0', StringSplitOptions.RemoveEmptyEntries)),
                _ => throw new SelectionException("Usage: plugin <pluginTypeId> | changed, with the paths on standard input"),
            };

            Write(OutputFile,
            [
                $"everything={(selection.Everything is null ? "false" : "true")}",
                $"projects={JsonSerializer.Serialize(selection.Projects.Keys)}",
                $"unit-tests={string.Join(' ', selection.UnitTests)}",
                $"docker-suites={string.Join(' ', selection.DockerSuites)}",
            ]);
            Write(SummaryFile, Report(selection));
            return 0;
        }
        catch (SelectionException refusal)
        {
            log.WriteLine($"::error::{refusal.Message}");
            return 1;
        }
    }

    private static string[] Report(Selection selection)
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

    private void Write(string? file, string[] lines)
    {
        foreach (var line in lines)
        {
            log.WriteLine(line);
        }

        if (!string.IsNullOrEmpty(file))
        {
            File.AppendAllLines(file, lines);
        }
    }
}
