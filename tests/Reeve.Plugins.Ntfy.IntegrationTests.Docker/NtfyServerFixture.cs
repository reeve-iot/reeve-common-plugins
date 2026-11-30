using System.Diagnostics;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Reeve.Plugins.Ntfy.IntegrationTests;

public sealed class NtfyServerFixture : IAsyncLifetime
{
    internal const string Image = "binwiederhier/ntfy:v2.28.0";

    internal const string Username = "svc";
    internal const string Password = "test-password";
    internal const string Token = "tk_reeveintegrationtest000000001";
    internal const string WritableTopicPrefix = "reeve_";
    internal const string ReadOnlyTopic = "readonly";

    private const string PasswordHash = "$2a$10$UMnaun0qynE/Sdh2E8O2hOf2t9PYQI.83i4.X7icscG1Quxs1qq36";

    private readonly IContainer container = new ContainerBuilder(Image)
        .WithCommand("serve")
        .WithEnvironment("NTFY_BASE_URL", "http://localhost")
        .WithEnvironment("NTFY_AUTH_FILE", "/tmp/user.db")
        .WithEnvironment("NTFY_AUTH_DEFAULT_ACCESS", "deny-all")
        .WithEnvironment("NTFY_AUTH_USERS", $"{Username}:{PasswordHash}:user")
        .WithEnvironment("NTFY_AUTH_ACCESS", $"{Username}:{WritableTopicPrefix}*:rw,{Username}:{ReadOnlyTopic}:ro")
        .WithEnvironment("NTFY_AUTH_TOKENS", $"{Username}:{Token}:integration")
        .WithPortBinding(80, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(80).ForPath("/v1/health")))
        .Build();

    private bool dockerAvailable;
    private Exception? startFailure;

    public string ServerUrl { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        dockerAvailable = DockerAvailable();
        if (!dockerAvailable)
            return;

        try
        {
            await container.StartAsync().ConfigureAwait(false);
            ServerUrl = $"http://{container.Hostname}:{container.GetMappedPublicPort(80)}";
        }
        catch (Exception ex)
        {
            startFailure = ex;
        }
    }

    public ValueTask DisposeAsync() => container.DisposeAsync();

    public void SkipIfUnavailable()
    {
        Assert.SkipUnless(dockerAvailable, "No Docker daemon is reachable, so there is no real ntfy server to test against.");
        if (startFailure is not null)
            throw new InvalidOperationException("The ntfy container failed to start.", startFailure);
    }

    public Task<IReadOnlyList<JsonElement>> PollAsync(string topic) => NtfySubscriber.PollAsync(ServerUrl, topic, Token);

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
