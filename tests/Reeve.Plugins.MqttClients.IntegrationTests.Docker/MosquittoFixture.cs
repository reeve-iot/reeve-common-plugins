using System.Diagnostics;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MQTTnet;
using Xunit;

namespace Reeve.Plugins.MqttClients.IntegrationTests;

public sealed class MosquittoFixture : IAsyncLifetime
{
    private const string Image = "eclipse-mosquitto:2.1.4";

    private readonly IContainer container = new ContainerBuilder(Image)
        .WithCommand("mosquitto", "-c", "/mosquitto-no-auth.conf")
        .WithPortBinding(1883, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("running"))
        .Build();

    private bool dockerAvailable;
    private Exception? startFailure;

    public string Host { get; private set; } = string.Empty;

    public int Port { get; private set; }

    public async ValueTask InitializeAsync()
    {
        dockerAvailable = DockerAvailable();
        if (!dockerAvailable)
            return;

        try
        {
            await container.StartAsync().ConfigureAwait(false);
            Host = container.Hostname;
            Port = container.GetMappedPublicPort(1883);
        }
        catch (Exception ex)
        {
            startFailure = ex;
        }
    }

    public ValueTask DisposeAsync() => container.DisposeAsync();

    public void SkipIfUnavailable()
    {
        Assert.SkipUnless(dockerAvailable, "No Docker daemon is reachable, so there is no real broker to test against.");
        if (startFailure is not null)
            throw new InvalidOperationException("The Mosquitto container failed to start.", startFailure);
    }

    public async Task<IMqttClient> ObserverAsync(string clientId, CancellationToken cancellationToken)
    {
        var client = new MqttClientFactory().CreateMqttClient();
        await client.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(Host, Port)
            .WithClientId(clientId)
            .WithCleanSession()
            .Build(), cancellationToken);
        return client;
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
            if (process is null)
                return false;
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

[CollectionDefinition(Name)]
public sealed class MosquittoCollection : ICollectionFixture<MosquittoFixture>
{
    public const string Name = "Mosquitto";
}
