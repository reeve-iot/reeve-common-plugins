using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Reeve.Plugins.DenonAvr.IntegrationTests;

public sealed class SimulatedReceiver(IContainer container)
{
    private const int ControlPort = 9099;

    private readonly HttpClient control = new() { Timeout = TimeSpan.FromSeconds(30) };

    public IContainer Container => container;

    public string Address => container.IpAddress;

    public async Task<JsonElement> StateAsync() =>
        JsonElement.Parse(await control.GetStringAsync($"http://{Address}:{ControlPort}/state"));

    public async Task WhenTelnetConnectedAsync()
    {
        using var response = await control.GetAsync($"http://{Address}:{ControlPort}/telnet");
        response.EnsureSuccessStatusCode();
    }

    public Task PanelAsync(params string[] commands) => PostAsync("/panel", string.Join('\n', commands));

    public Task SetReachableAsync(bool reachable) => PostAsync("/reachable", reachable ? "true" : "false");

    public async Task ResetAsync()
    {
        await SetReachableAsync(true);
        await PanelAsync("ZMOFF", "Z2OFF", "Z3OFF", "MV30", "MUOFF", "MSSTEREO", "Z230", "Z2MUOFF");
    }

    private async Task PostAsync(string path, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "text/plain");
        using var response = await control.PostAsync($"http://{Address}:{ControlPort}{path}", content);
        response.EnsureSuccessStatusCode();
    }
}

public sealed class DenonAvrSimulatorFixture : IAsyncLifetime
{
    internal const string PythonImage = "python:3.13-alpine";

    private const string SimulatorFile = "denon_avr_simulator.py";

    private readonly List<IContainer> containers = [];
    private bool dockerAvailable;
    private Exception? startFailure;

    public SimulatedReceiver Heos { get; private set; } = null!;

    public SimulatedReceiver Port80 { get; private set; } = null!;

    public SimulatedReceiver StatusDocuments { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        dockerAvailable = DockerAvailable();
        if (!dockerAvailable) return;

        try
        {
            Heos = await StartAsync("--family", "avr-x-2016", "--zones", "2", "--model", "AVC-X3700H", "--name", "Living Room");
            Port80 = await StartAsync("--family", "avr-x", "--zones", "3", "--model", "AVR-X4100W", "--name", "Den");
            StatusDocuments = await StartAsync("--family", "avr", "--zones", "2", "--model", "AVR-3312", "--name", "Attic");
        }
        catch (Exception ex)
        {
            startFailure = ex;
        }
    }

    private async Task<SimulatedReceiver> StartAsync(params string[] arguments)
    {
        var simulator = Path.Combine(AppContext.BaseDirectory, "simulator", SimulatorFile);
        var container = new ContainerBuilder(PythonImage)
            .WithResourceMapping(File.ReadAllBytes(simulator), FilePath.Of("/simulator/" + SimulatorFile))
            .WithCommand(["python", "-u", "/simulator/" + SimulatorFile, .. arguments])
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilMessageIsLogged("Denon AVR simulator ready", wait => wait.WithTimeout(TimeSpan.FromMinutes(2))))
            .Build();
        containers.Add(container);
        await container.StartAsync().ConfigureAwait(false);
        return new SimulatedReceiver(container);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var container in containers)
            await container.DisposeAsync().ConfigureAwait(false);
    }

    public void SkipIfUnavailable()
    {
        Assert.SkipUnless(dockerAvailable, "No Docker daemon is reachable, so there is no simulated receiver to test against.");
        if (startFailure is not null)
            throw new InvalidOperationException($"The receiver simulator did not start in {PythonImage}.", startFailure);
    }

    private static bool DockerAvailable()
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
