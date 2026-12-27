namespace Reeve.TestSelection.Tests;

public sealed class MadeUpRepository : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("test-selection-");

    public MadeUpRepository()
    {
        Project("src/Lamp", Compile("$(MSBuildThisFileDirectory)../Shared/Retry.cs"));
        Write("src/Lamp/reeve-plugin.json", """{"pluginTypeId":"lamp"}""");
        Project("src/Lock", Compile(@"..\Shared\Retry.cs"), Compile(@"..\Shared\Lease.cs"));
        Write("src/Lock/reeve-plugin.json", """{"pluginTypeId":"lock"}""");
        Project("src/LockPro");
        Write("src/LockPro/reeve-plugin.json", """{"pluginTypeId":"lock-pro"}""");

        Project("tests/Lamp.Simulator");
        Project("tests/Lamp.Tests", Reference(@"..\..\src\Lamp\Lamp.csproj"), Reference(@"..\Lamp.Simulator\Lamp.Simulator.csproj"));
        Project("tests/Lock.Tests", Reference(@"..\..\src\Lock\Lock.csproj"), Compile(@"..\Lamp.Tests\Clock.cs"));
        Project("tests/LockPro.Tests", Reference(@"..\..\src\LockPro\LockPro.csproj"));
        Project("tests/Lock.IntegrationTests.Docker", Reference(@"..\..\src\Lock\Lock.csproj"), Compile(@"..\Lock.Tests\Support\*.cs"));
        Project("tests/Both.IntegrationTests.Docker", Reference(@"..\..\src\Lamp\Lamp.csproj"), Reference(@"..\..\src\Lock\Lock.csproj"));
    }

    public string Root => _root.FullName;

    public static string Compile(string path) => $"""<Compile Include="{path}" />""";

    public static string Reference(string path) => $"""<ProjectReference Include="{path}" />""";

    public void Project(string directory, params string[] items) => Write(
        $"{directory}/{Path.GetFileName(directory)}.csproj",
        $"""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>{string.Concat(items)}</ItemGroup></Project>""");

    public void Write(string path, string content)
    {
        var file = new FileInfo(Path.Combine(_root.FullName, path));
        file.Directory!.Create();
        File.WriteAllText(file.FullName, content);
    }

    public void Delete(string directory) => Directory.Delete(Path.Combine(_root.FullName, directory), recursive: true);

    public Repository Open() => new(_root.FullName);

    public void Dispose() => _root.Delete(recursive: true);
}
