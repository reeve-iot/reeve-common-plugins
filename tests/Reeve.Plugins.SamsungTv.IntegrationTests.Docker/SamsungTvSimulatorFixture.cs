using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using Reeve.Plugins.SamsungTv.Scenarios;
using Xunit;

namespace Reeve.Plugins.SamsungTv.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class SamsungTvSimulatorCollection : ICollectionFixture<SamsungTvSimulatorFixture>
{
    public const string Name = "Samsung TV simulator";
}

public sealed class SamsungTvSimulatorFixture : IAsyncLifetime, ISimulatedTv
{
    private const string ImageName = "reeve-samsungtv-simulator:test";
    private const int TestPort = 8099;

    private readonly HttpClient test = new() { Timeout = TimeSpan.FromSeconds(30) };
    private IFutureDockerImage? image;
    private IContainer? container;
    private bool dockerAvailable;
    private Exception? startFailure;

    public string Host { get; private set; } = string.Empty;
    public int PlainPort => SamsungTvSettings.PlainPort;
    public int TlsPort => SamsungTvSettings.TlsPort;
    public int RendererPort => SamsungTvSettings.RendererPort;
    public int WakePort => WakeOnLan.DefaultPort;

    public async ValueTask InitializeAsync()
    {
        dockerAvailable = DockerAvailable();
        if (!dockerAvailable) return;

        try
        {
            image = new ImageFromDockerfileBuilder()
                .WithDockerfileDirectory(Path.Combine(AppContext.BaseDirectory, "simulator"))
                .WithName(ImageName)
                .WithDeleteIfExists(false)
                .WithCleanUp(false)
                .Build();
            await image.CreateAsync().ConfigureAwait(false);

            container = new ContainerBuilder(image)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Samsung TV simulator ready"))
                .Build();
            await container.StartAsync().ConfigureAwait(false);
            Host = container.IpAddress;
            test.BaseAddress = new Uri($"http://{Host}:{TestPort}/");
            await ResetAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            startFailure = ex;
        }
    }

    public async ValueTask DisposeAsync()
    {
        test.Dispose();
        if (container is not null) await container.DisposeAsync().ConfigureAwait(false);
    }

    public async Task StartTestAsync()
    {
        Assert.SkipUnless(dockerAvailable, "No Docker daemon is reachable, so there is no simulated Samsung TV to test against.");
        if (startFailure is not null)
            throw new InvalidOperationException("The Samsung TV simulator did not start.", startFailure);
        await ResetAsync().ConfigureAwait(false);
    }

    public async Task<JsonObject> ResetAsync() => await PostAsync("reset", new JsonObject()).ConfigureAwait(false);

    public async Task<JsonObject> SetAsync(JsonObject settings) => await PostAsync("settings", settings).ConfigureAwait(false);

    public async Task<JsonObject> StateAsync() =>
        (await test.GetFromJsonAsync<JsonObject>("state").ConfigureAwait(false))!;

    public async Task<JsonObject> StateWhenAsync(string reached, int count) =>
        (await test.GetFromJsonAsync<JsonObject>($"state?wait={reached}&count={count}").ConfigureAwait(false))!;

    private async Task<JsonObject> PostAsync(string path, JsonObject body)
    {
        using var response = await test.PostAsJsonAsync(path, body).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonObject>().ConfigureAwait(false))!;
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
