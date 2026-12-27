using AwesomeAssertions;

namespace Reeve.TestSelection.Tests;

public sealed class CommandLineTests : IDisposable
{
    private readonly MadeUpRepository _repository = new();
    private readonly DirectoryInfo _runner = Directory.CreateTempSubdirectory("test-selection-runner-");
    private readonly StringWriter _log = new();

    private string OutputFile => Path.Combine(_runner.FullName, "output");

    private string SummaryFile => Path.Combine(_runner.FullName, "summary");

    public void Dispose()
    {
        _repository.Dispose();
        _runner.Delete(recursive: true);
        _log.Dispose();
    }

    [Fact]
    public void Changed_paths_become_the_outputs_of_the_job_and_the_reasons_its_summary()
    {
        Run(["changed"], "src/Lamp/Lamp.cs", "docs/a page.md").Should().Be(0);

        Outputs().Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["everything"] = "false",
            ["projects"] = """["src/Lamp/Lamp.csproj","tests/Both.IntegrationTests.Docker/Both.IntegrationTests.Docker.csproj","tests/Lamp.Tests/Lamp.Tests.csproj"]""",
            ["unit-tests"] = "tests/Lamp.Tests/Lamp.Tests.csproj",
            ["docker-suites"] = "tests/Both.IntegrationTests.Docker/Both.IntegrationTests.Docker.csproj",
        });
        File.ReadAllText(SummaryFile).Should().ContainAll("Lamp.Tests", "src/Lamp/Lamp.cs changed");
    }

    [Fact]
    public void A_path_of_no_project_reports_everything_and_names_the_path()
    {
        Run(["changed"], "something new").Should().Be(0);

        Outputs()["everything"].Should().Be("true");
        File.ReadAllText(SummaryFile).Should().Contain("something new");
    }

    [Fact]
    public void No_changed_path_selects_no_project()
    {
        Run(["changed"]).Should().Be(0);

        Outputs().Should().Contain("everything", "false").And.Contain("projects", "[]").And.Contain("docker-suites", string.Empty);
    }

    [Fact]
    public void A_released_plugin_is_taken_from_the_arguments()
    {
        Run(["plugin", "lock-pro"]).Should().Be(0);

        Outputs()["unit-tests"].Should().Be("tests/LockPro.Tests/LockPro.Tests.csproj");
    }

    [Theory]
    [InlineData("plugin", "kettle")]
    [InlineData("plugin")]
    [InlineData("chnaged")]
    public void A_refusal_fails_with_an_error_and_leaves_no_output(params string[] args)
    {
        Run(args).Should().NotBe(0);

        _log.ToString().Should().StartWith("::error::");
        File.Exists(OutputFile).Should().BeFalse();
    }

    private int Run(string[] args, params string[] changedFiles)
    {
        using var input = new StringReader(string.Concat(changedFiles.Select(file => file + '\0')));
        return new CommandLine(_repository.Root, _log) { OutputFile = OutputFile, SummaryFile = SummaryFile }.Run(args, input);
    }

    private Dictionary<string, string> Outputs() =>
        File.ReadLines(OutputFile).Select(line => line.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1]);
}
