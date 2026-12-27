namespace Reeve.TestSelection;

public sealed record Selection(string? Everything, IReadOnlyDictionary<string, string> Projects)
{
    public IEnumerable<string> UnitTests => Projects.Keys.Where(path => path.EndsWith(".Tests.csproj", StringComparison.Ordinal));

    public IEnumerable<string> DockerSuites =>
        Projects.Keys.Where(path => path.EndsWith(".IntegrationTests.Docker.csproj", StringComparison.Ordinal));
}
