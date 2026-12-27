using AwesomeAssertions;

namespace Reeve.TestSelection.Tests;

public sealed class SelectionTests : IDisposable
{
    private readonly MadeUpRepository _repository = new();

    public void Dispose() => _repository.Dispose();

    [Theory]
    [InlineData("src/Lamp/Lamp.cs", "Lamp.Tests", "Both.IntegrationTests.Docker")]
    [InlineData("src/Lock/Lock.cs", "Lock.Tests", "Both.IntegrationTests.Docker Lock.IntegrationTests.Docker")]
    [InlineData("src/LockPro/LockPro.cs", "LockPro.Tests", "")]
    [InlineData("tests/Lock.Tests/LockTests.cs", "Lock.Tests", "")]
    [InlineData("tests/Lamp.Simulator/Program.cs", "Lamp.Tests", "")]
    [InlineData("tests/Lock.IntegrationTests.Docker/simulator/Dockerfile", "", "Lock.IntegrationTests.Docker")]
    [InlineData("tests/Lamp.Tests/Clock.cs", "Lamp.Tests Lock.Tests", "")]
    [InlineData("tests/Lock.Tests/Support/Deleted.cs", "Lock.Tests", "Lock.IntegrationTests.Docker")]
    [InlineData("tests/Lock.Tests/Support/Nested/Other.cs", "Lock.Tests", "")]
    [InlineData("src/Shared/Lease.cs", "Lock.Tests", "Both.IntegrationTests.Docker Lock.IntegrationTests.Docker")]
    [InlineData("src/Shared/Retry.cs", "Lamp.Tests Lock.Tests", "Both.IntegrationTests.Docker Lock.IntegrationTests.Docker")]
    public void A_change_selects_the_tests_that_use_the_file(string file, string unitTests, string dockerSuites)
    {
        var selection = _repository.Open().Changed([file]);

        selection.Everything.Should().BeNull();
        Names(selection.UnitTests).Should().Be(unitTests);
        Names(selection.DockerSuites).Should().Be(dockerSuites);
    }

    [Theory]
    [InlineData("Directory.Packages.props")]
    [InlineData("Plugins.slnx")]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData("tools/generator/Generator.cs")]
    [InlineData("tools/README.md")]
    [InlineData("something-new")]
    [InlineData("src/Shared/LinkedByNobody.cs")]
    [InlineData("tests/helpers.sh")]
    public void A_file_of_no_project_selects_everything(string file)
    {
        var selection = _repository.Open().Changed(["src/Lamp/Lamp.cs", file]);

        selection.Everything.Should().Contain(file);
    }

    [Fact]
    public void Documentation_alone_selects_nothing()
    {
        var selection = _repository.Open().Changed(["README.md", "docs/reference/lamp.md", "LICENSE", "renovate.json"]);

        selection.Everything.Should().BeNull();
        selection.Projects.Should().BeEmpty();
    }

    [Fact]
    public void Documentation_beside_a_change_does_not_widen_it() =>
        Names(_repository.Open().Changed(["CHANGELOG.md", "src/Lamp/Lamp.cs"]).UnitTests).Should().Be("Lamp.Tests");

    [Fact]
    public void A_deleted_project_selects_everything()
    {
        _repository.Delete("src/LockPro");
        _repository.Delete("tests/LockPro.Tests");

        var selection = _repository.Open().Changed(["src/LockPro/LockPro.csproj", "tests/LockPro.Tests/LockPro.Tests.csproj"]);

        selection.Everything.Should().Contain("src/LockPro/LockPro.csproj");
    }

    [Fact]
    public void A_dependency_is_followed_through_several_projects()
    {
        _repository.Project("src/Core");
        _repository.Project("src/Hub", MadeUpRepository.Reference(@"..\Core\Core.csproj"));
        _repository.Project("tests/Hub.Tests", MadeUpRepository.Reference(@"..\..\src\Hub\Hub.csproj"));

        var selection = _repository.Open().Changed(["src/Core/Core.cs"]);

        Names(selection.UnitTests).Should().Be("Hub.Tests");
        selection.Projects["tests/Hub.Tests/Hub.Tests.csproj"].Should().ContainAll("Hub", "Core", "src/Core/Core.cs");
    }

    [Fact]
    public void A_released_plugin_selects_the_tests_that_reference_it()
    {
        var selection = _repository.Open().Plugin("lock");

        selection.Everything.Should().BeNull();
        Names(selection.UnitTests).Should().Be("Lock.Tests");
        Names(selection.DockerSuites).Should().Be("Both.IntegrationTests.Docker Lock.IntegrationTests.Docker");
    }

    [Fact]
    public void An_unknown_plugin_is_refused() =>
        _repository.Open().Invoking(repository => repository.Plugin("kettle"))
            .Should().Throw<SelectionException>().WithMessage("*kettle*");

    [Fact]
    public void A_released_plugin_without_unit_tests_is_refused()
    {
        _repository.Delete("tests/Lock.Tests");

        _repository.Open().Invoking(repository => repository.Plugin("lock"))
            .Should().Throw<SelectionException>().WithMessage("*'lock'*");
    }

    [Fact]
    public void A_path_only_MSBuild_can_resolve_is_refused()
    {
        _repository.Project("src/Hub", MadeUpRepository.Compile("$(SharedRoot)/Retry.cs"));

        _repository.Invoking(repository => repository.Open())
            .Should().Throw<SelectionException>().WithMessage("*src/Hub/Hub.csproj*$(SharedRoot)/Retry.cs*");
    }

    [Fact]
    public void A_build_file_beside_the_projects_is_refused()
    {
        _repository.Write("src/Directory.Build.props", "<Project />");

        _repository.Invoking(repository => repository.Open())
            .Should().Throw<SelectionException>().WithMessage("*src/Directory.Build.props*");
    }

    private static string Names(IEnumerable<string> paths) => string.Join(' ', paths.Select(Path.GetFileNameWithoutExtension));
}
