using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;

namespace Reeve.Plugins.HomeKitController.IntegrationTests;

public class HapSimulatorFixture : IAsyncLifetime
{
    public const string SetupCode = "031-45-154";
    private const string PythonVariable = "HOMEKIT_SIM_PYTHON";
    private const string ImageVariable = "HOMEKIT_SIM_IMAGE";
    private const int HapPort = 51826;
    private const int ControlPort = 8080;

    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private IFutureDockerImage? image;
    private IContainer? container;
    private Process? process;
    private string? skipReason;
    private Exception? startFailure;

    public string Host { get; private set; } = string.Empty;

    public int Port { get; private set; }

    public string AdvertisedAddress { get; private set; } = string.Empty;

    protected virtual bool Advertise => false;

    private string AdvertiseValue => Advertise ? "1" : "0";

    private Uri Control { get; set; } = new("http://localhost");

    private static string SimulatorDirectory => Path.Combine(AppContext.BaseDirectory, "Simulator");

    public async ValueTask InitializeAsync()
    {
        try
        {
            if (Environment.GetEnvironmentVariable(PythonVariable) is { Length: > 0 } python)
            {
                StartProcess(python);
            }
            else if (DockerAvailable())
            {
                await StartContainerAsync().ConfigureAwait(false);
            }
            else
            {
                skipReason = $"No Docker daemon is reachable and {PythonVariable} is not set, so there is no HomeKit accessory to test against.";
                return;
            }

            await WaitUntilReadyAsync().ConfigureAwait(false);
            AdvertisedAddress = (await HealthAsync().ConfigureAwait(false)).GetProperty("address").GetString()!;
        }
        catch (Exception ex)
        {
            startFailure = ex;
        }
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        http.Dispose();
        if (process is not null)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            process.Dispose();
        }

        if (container is not null)
        {
            await container.DisposeAsync().ConfigureAwait(false);
        }

        if (image is not null)
        {
            await image.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void SkipIfUnavailable()
    {
        Assert.SkipWhen(skipReason is not null, skipReason ?? string.Empty);
        if (startFailure is not null)
        {
            throw new InvalidOperationException("The HomeKit accessory simulator failed to start.", startFailure);
        }
    }

    public async Task<JsonElement> ValueAsync(string accessory, string service, string characteristic)
    {
        using var document = JsonDocument.Parse(await http.GetStringAsync(new Uri(Control, "/state")).ConfigureAwait(false));
        return document.RootElement.GetProperty(accessory).GetProperty(service).GetProperty(characteristic).Clone();
    }

    public async Task SetAsync(string accessory, string service, string characteristic, object value)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["accessory"] = accessory,
            ["service"] = service,
            ["characteristic"] = characteristic,
            ["value"] = value,
        });
        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(new Uri(Control, "/set"), content).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task<bool> IsPairedAsync() => (await HealthAsync().ConfigureAwait(false)).GetProperty("paired").GetBoolean();

    private async Task<JsonElement> HealthAsync()
    {
        using var document = JsonDocument.Parse(await http.GetStringAsync(new Uri(Control, "/health")).ConfigureAwait(false));
        return document.RootElement.Clone();
    }

    private void StartProcess(string python)
    {
        Host = IPAddress.Loopback.ToString();
        Port = FreePort();
        var controlPort = FreePort();
        Control = new Uri($"http://{Host}:{controlPort}");

        var start = new ProcessStartInfo(python)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Path.Combine(SimulatorDirectory, "hap_simulator.py"));
        start.Environment["HAP_PORT"] = Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["CONTROL_PORT"] = controlPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["HAP_PINCODE"] = SetupCode;
        start.Environment["HAP_ADVERTISE"] = AdvertiseValue;
        start.Environment["HAP_STATE_FILE"] = Path.Combine(Path.GetTempPath(), $"hap-simulator-{Guid.NewGuid():N}.state");
        process = Process.Start(start) ?? throw new InvalidOperationException("The simulator process did not start.");
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    private async Task StartContainerAsync()
    {
        ContainerBuilder builder;
        if (Environment.GetEnvironmentVariable(ImageVariable) is { Length: > 0 } prebuilt)
        {
            builder = new ContainerBuilder(prebuilt);
        }
        else
        {
            image = new ImageFromDockerfileBuilder()
                .WithDockerfileDirectory(SimulatorDirectory)
                .WithDockerfile("Dockerfile")
                .WithCleanUp(true)
                .Build();
            await image.CreateAsync().ConfigureAwait(false);
            builder = new ContainerBuilder(image);
        }

        container = builder
            .WithEnvironment("HAP_PINCODE", SetupCode)
            .WithEnvironment("HAP_ADVERTISE", AdvertiseValue)
            .WithPortBinding(HapPort, assignRandomHostPort: true)
            .WithPortBinding(ControlPort, assignRandomHostPort: true)
            .Build();
        await container.StartAsync().ConfigureAwait(false);

        Host = container.Hostname;
        Port = container.GetMappedPublicPort(HapPort);
        Control = new Uri($"http://{container.Hostname}:{container.GetMappedPublicPort(ControlPort)}");
    }

    private async Task WaitUntilReadyAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            try
            {
                using var response = await http.GetAsync(new Uri(Control, "/health"), deadline.Token).ConfigureAwait(false);
                using var probe = new TcpClient();
                await probe.ConnectAsync(Host, Port, deadline.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or SocketException)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), deadline.Token).ConfigureAwait(false);
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static bool DockerAvailable()
    {
        try
        {
            using var docker = Process.Start(new ProcessStartInfo("docker", "version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (docker is null)
            {
                return false;
            }

            if (!docker.WaitForExit(5000))
            {
                docker.Kill(entireProcessTree: true);
                return false;
            }

            return docker.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}

public sealed class AdvertisingSimulatorFixture : HapSimulatorFixture
{
    protected override bool Advertise => true;
}
