using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Reeve.Plugins.Sonos.IntegrationTests;

public sealed class SonosSimulatorFixture : IAsyncLifetime
{
    internal const string PythonImage = "python:3.14-alpine";

    private static readonly TimeSpan ReadinessTimeout = TimeSpan.FromMinutes(2);

    private readonly IContainer container;
    private readonly HttpClient admin = new() { Timeout = TimeSpan.FromSeconds(10) };
    private bool dockerAvailable;
    private Exception? startFailure;

    public string Address { get; private set; } = string.Empty;

    public SonosSimulatorFixture()
    {
        container = Simulator("--own-addresses")
            .WithCreateParameterModifier(parameters => parameters.HostConfig!.CapAdd = ["NET_ADMIN"])
            .Build();
    }

    internal static ContainerBuilder Simulator(params string[] options) =>
        new ContainerBuilder(PythonImage)
            .WithResourceMapping(DirectoryPath.Of(Path.Combine(AppContext.BaseDirectory, "simulator")), DirectoryPath.Of("/sim"))
            .WithCommand(["python", "-u", "/sim/sonos_simulator.py", "/sim/household.json", .. options])
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilMessageIsLogged("Sonos simulator ready", wait => wait.WithTimeout(ReadinessTimeout)));

    public async ValueTask InitializeAsync()
    {
        dockerAvailable = DockerAvailable();
        if (!dockerAvailable) return;

        try
        {
            await container.StartAsync().ConfigureAwait(false);
            Address = container.IpAddress;
            await ResetAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            startFailure = ex;
        }
    }

    public async ValueTask DisposeAsync()
    {
        admin.Dispose();
        await container.DisposeAsync().ConfigureAwait(false);
    }

    public void SkipIfUnavailable()
    {
        Assert.SkipUnless(dockerAvailable, "No Docker daemon is reachable, so there is no Sonos simulator to test against.");
        if (startFailure is not null)
            throw new InvalidOperationException($"The Sonos simulator did not start in {PythonImage}.", startFailure);
    }

    public string StaticSpeaker => Address;

    public async Task ResetAsync() =>
        (await admin.PostAsync($"http://{Address}:1400/sim/reset", null)).EnsureSuccessStatusCode();

    public async Task PatchAsync(JsonObject patch)
    {
        using var content = new StringContent(patch.ToJsonString(), Encoding.UTF8, "application/json");
        (await admin.PostAsync($"http://{Address}:1400/sim/state", content)).EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<SimulatorAction>> CommandsAsync()
    {
        var log = await admin.GetFromJsonAsync<JsonArray>($"http://{Address}:1400/sim/log");
        return log!
            .Select(entry => new SimulatorAction(
                (string)entry!["speaker"]!, (string)entry["service"]!, (string)entry["action"]!,
                entry["args"]!.AsObject().ToDictionary(a => a.Key, a => (string?)a.Value ?? "")))
            .Where(a => !a.Action.StartsWith("Get", StringComparison.Ordinal) && a.Action != "Browse")
            .ToList();
    }

    internal static bool DockerAvailable()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("docker", "version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (process is null) return false;
            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}

public sealed record SimulatorAction(string Speaker, string Service, string Action, IReadOnlyDictionary<string, string> Args);
