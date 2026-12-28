using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MQTTnet;
using Reeve.IntegrationTests;
using Xunit;

namespace Reeve.Plugins.MqttClients.IntegrationTests;

public sealed class MosquittoFixture : IAsyncLifetime
{
    private const string Image = "eclipse-mosquitto:2";

    private const string ImageFromBeforeMqtt5 = "eclipse-mosquitto:1.5.8";

    private IContainer? container;

    private bool dockerAvailable;
    private Exception? startFailure;

    public string Host { get; private set; } = string.Empty;

    public int Port { get; private set; }

    public async ValueTask InitializeAsync()
    {
        dockerAvailable = DockerDaemon.IsReachable();
        if (!dockerAvailable)
            return;

        try
        {
            container = new ContainerBuilder(Image)
                .WithCommand("mosquitto", "-c", "/mosquitto-no-auth.conf")
                .WithPortBinding(1883, assignRandomHostPort: true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("running"))
                .Build();
            await container.StartAsync().ConfigureAwait(false);
            Host = container.Hostname;
            Port = container.GetMappedPublicPort(1883);
        }
        catch (Exception ex)
        {
            startFailure = ex;
        }
    }

    public static async Task<IContainer> StartWithLoginAsync(string username, string password, CancellationToken cancellationToken)
    {
        var container = new ContainerBuilder(Image)
            .WithCommand("sh", "-c",
                $"mosquitto_passwd -b -c /tmp/p {username} {password} && chown mosquitto /tmp/p && "
                + @"printf 'listener 1883\nallow_anonymous false\npassword_file /tmp/p\n' > /tmp/c && exec mosquitto -c /tmp/c")
            .WithPortBinding(1883, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("running"))
            .Build();
        await container.StartAsync(cancellationToken);
        return container;
    }

    public static async Task<IContainer> StartWithAsync(string configuration, string accessRules, CancellationToken cancellationToken)
    {
        var container = new ContainerBuilder(Image)
            .WithCommand("sh", "-c",
                $@"printf '{accessRules}\n' > /tmp/a && printf 'listener 1883\nallow_anonymous true\nacl_file /tmp/a\n{configuration}\n' > /tmp/c "
                + "&& chown mosquitto /tmp/a && exec mosquitto -c /tmp/c")
            .WithPortBinding(1883, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("running"))
            .Build();
        await container.StartAsync(cancellationToken);
        return container;
    }

    public static async Task<IContainer> StartStoppableAsync(CancellationToken cancellationToken)
    {
        var container = new ContainerBuilder(Image)
            .WithCommand("sh", "-c", "while true; do [ -e /tmp/stopped ] || mosquitto -c /mosquitto-no-auth.conf; sleep 0.1; done")
            .WithPortBinding(1883, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("running"))
            .Build();
        await container.StartAsync(cancellationToken);
        return container;
    }

    public static Task StopBrokerAsync(IContainer container, CancellationToken cancellationToken) =>
        RunAsync(container, "touch /tmp/stopped && killall mosquitto", cancellationToken);

    public static Task StartBrokerAgainAsync(IContainer container, CancellationToken cancellationToken) =>
        RunAsync(container, "rm /tmp/stopped", cancellationToken);

    private static async Task RunAsync(IContainer container, string command, CancellationToken cancellationToken)
    {
        var result = await container.ExecAsync(["sh", "-c", command], cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"'{command}' failed in the broker container: {result.Stderr}");
    }

    public static async Task<IContainer> StartFromBeforeMqtt5Async(CancellationToken cancellationToken)
    {
        var container = new ContainerBuilder(ImageFromBeforeMqtt5)
            .WithPortBinding(1883, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Opening ipv4 listen socket"))
            .Build();
        await container.StartAsync(cancellationToken);
        return container;
    }

    public static async Task<IContainer> StartRefusingSubscriptionsAsync(string username, string password, CancellationToken cancellationToken)
    {
        var container = new ContainerBuilder(Image)
            .WithCommand("sh", "-c",
                $"mosquitto_ctrl dynsec init /tmp/d {username} {password} && "
                + @"sed -i 's/""topic"":""#"",""allow"":true/""topic"":""#"",""allow"":false/g' /tmp/d && chown mosquitto /tmp/d && "
                + @"printf 'listener 1883\nallow_anonymous false\nplugin /usr/lib/mosquitto_dynamic_security.so\nplugin_opt_config_file /tmp/d\n' > /tmp/c "
                + "&& exec mosquitto -c /tmp/c")
            .WithPortBinding(1883, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("running"))
            .Build();
        await container.StartAsync(cancellationToken);
        return container;
    }

    public ValueTask DisposeAsync() => container?.DisposeAsync() ?? ValueTask.CompletedTask;

    public void SkipIfUnavailable()
    {
        Assert.SkipUnless(dockerAvailable, "No Docker daemon is reachable, so there is no real broker to test against.");
        if (startFailure is not null)
            throw new InvalidOperationException("The Mosquitto container failed to start.", startFailure);
    }

    public Task<IMqttClient> ObserverAsync(string clientId, CancellationToken cancellationToken) =>
        ObserverAsync(Host, Port, clientId, cancellationToken);

    public static async Task<IMqttClient> ObserverAsync(string host, int port, string clientId, CancellationToken cancellationToken)
    {
        var client = new MqttClientFactory().CreateMqttClient();
        await client.ConnectAsync(new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId(clientId)
            .WithCleanSession()
            .Build(), cancellationToken);
        return client;
    }
}

[CollectionDefinition(Name)]
public sealed class MosquittoCollection : ICollectionFixture<MosquittoFixture>
{
    public const string Name = "Mosquitto";
}
