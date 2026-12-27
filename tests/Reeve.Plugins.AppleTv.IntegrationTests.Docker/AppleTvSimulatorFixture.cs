using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Reeve.Plugins.AppleTv.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class AppleTvSimulatorCollection : ICollectionFixture<AppleTvSimulatorFixture>
{
    public const string Name = "Apple TV simulator";
}

public sealed class AppleTvSimulatorFixture : IAsyncLifetime
{
    public const string Pin = "1111";

    private const string ImageVariable = "APPLE_TV_SIM_IMAGE";
    private const string VolumeRead = "companion _mcc _mcc=5";
    private const int ControlPort = 8080;

    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private IContainer? container;
    private bool dockerAvailable;
    private Exception? startFailure;

    public string Host { get; private set; } = "";

    public string Name { get; } = $"Living Room {Guid.NewGuid():N}"[..20];

    public async ValueTask InitializeAsync()
    {
        dockerAvailable = DockerAvailable();
        if (!dockerAvailable) return;
        try
        {
            container = (await BuilderAsync())
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(ControlPort).ForPath("/state")))
                .WithEnvironment("DEVICE_NAME", Name)
                .WithPortBinding(ControlPort, assignRandomHostPort: true)
                .Build();
            await container.StartAsync();
            Host = container.IpAddress;
            http.BaseAddress = new Uri($"http://{Host}:{ControlPort}/");
        }
        catch (Exception ex)
        {
            startFailure = ex;
        }
    }

    private static async Task<ContainerBuilder> BuilderAsync()
    {
        if (Environment.GetEnvironmentVariable(ImageVariable) is { Length: > 0 } prebuilt) return new ContainerBuilder(prebuilt);
        var image = new ImageFromDockerfileBuilder()
            .WithDockerfileDirectory(Path.Combine(AppContext.BaseDirectory, "simulator"))
            .Build();
        await image.CreateAsync();
        return new ContainerBuilder(image);
    }

    public async ValueTask DisposeAsync()
    {
        http.Dispose();
        if (container is not null) await container.DisposeAsync();
    }

    public async Task StartTestAsync()
    {
        Assert.SkipUnless(dockerAvailable, "No Docker daemon is reachable, so there is no simulated Apple TV to test against.");
        if (startFailure is not null) throw new InvalidOperationException("The Apple TV simulator did not start.", startFailure);
        await DoAsync("reset");
    }

    public Task DoAsync(string name, object? arguments = null) => PostAsync(null, name, arguments);

    public Task PlayAsync(string usecase, object? arguments = null) => PostAsync("mrp", usecase, arguments);

    public Task CompanionAsync(string usecase, object? arguments = null) => PostAsync("companion", usecase, arguments);

    private async Task PostAsync(string? protocol, string name, object? arguments)
    {
        using var response = await http.PostAsJsonAsync("usecase", new { protocol, name, arguments = arguments ?? new { } });
        response.EnsureSuccessStatusCode();
    }

    public async Task<JsonObject> StateAsync() => (await http.GetFromJsonAsync<JsonObject>("state"))!;

    public async Task<JsonObject> StateAsync(Func<JsonObject, bool> holds, string what)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var state = await StateAsync();
            if (holds(state)) return state;
            if (patience.IsCancellationRequested) throw new TimeoutException($"The simulator never showed: {what}. It shows {state}.");
            await Task.Yield();
        }
    }

    public async Task<IReadOnlyList<string>> CommandsAsync() =>
    [
        .. (await StateAsync())["received"]!.AsArray()
            .Select(r => $"{r!["protocol"]} {r["name"]} {Compact(r["content"]!)}")
            .Where(command => command != VolumeRead),
    ];

    private static string Compact(JsonNode content) =>
        string.Join(' ', content.AsObject().Select(field => $"{field.Key}={field.Value?.ToJsonString().Trim('"')}"));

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
            return process is not null && process.WaitForExit(5000) && process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
