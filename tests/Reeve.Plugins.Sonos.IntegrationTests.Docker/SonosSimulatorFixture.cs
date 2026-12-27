using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Reeve.IntegrationTests;
using Xunit;

namespace Reeve.Plugins.Sonos.IntegrationTests;

public sealed class SonosSimulatorFixture : IAsyncLifetime
{
    internal const string PythonImage = "python:3.14-alpine";

    private static readonly TimeSpan ReadinessTimeout = TimeSpan.FromMinutes(2);

    private IContainer? container;
    private readonly HttpClient admin = new() { Timeout = TimeSpan.FromSeconds(10) };
    private bool dockerAvailable;
    private Exception? startFailure;

    public string Address { get; private set; } = string.Empty;

    internal static ContainerBuilder Simulator(params string[] options) =>
        new ContainerBuilder(PythonImage)
            .WithResourceMapping(DirectoryPath.Of(Path.Combine(AppContext.BaseDirectory, "simulator")), DirectoryPath.Of("/sim"))
            .WithCommand(["python", "-u", "/sim/sonos_simulator.py", "/sim/household.json", .. options])
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilMessageIsLogged("Sonos simulator ready", wait => wait.WithTimeout(ReadinessTimeout)));

    public async ValueTask InitializeAsync()
    {
        dockerAvailable = DockerDaemon.IsReachable();
        if (!dockerAvailable) return;

        try
        {
            container = Simulator("--own-addresses")
                .WithCreateParameterModifier(parameters => parameters.HostConfig!.CapAdd = ["NET_ADMIN"])
                .Build();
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
        if (container is not null) await container.DisposeAsync().ConfigureAwait(false);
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
}

public sealed record SimulatorAction(string Speaker, string Service, string Action, IReadOnlyDictionary<string, string> Args);
