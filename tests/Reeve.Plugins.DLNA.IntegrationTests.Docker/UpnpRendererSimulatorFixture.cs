using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Reeve.IntegrationTests;
using Xunit;

namespace Reeve.Plugins.DLNA.IntegrationTests;

public sealed class UpnpRendererSimulatorFixture : IAsyncLifetime
{
    internal const string RendererImage = "giof71/gmrender-resurrect:debian-2025-10-10";

    private const int RendererPort = 49494;

    private static readonly TimeSpan ReadinessTimeout = TimeSpan.FromMinutes(2);

    private IContainer? _container;

    private bool dockerAvailable;
    private Exception? startFailure;

    public string DescriptionUrl { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        dockerAvailable = DockerDaemon.IsReachable();
        if (!dockerAvailable)
            return;

        try
        {
            _container = new ContainerBuilder(RendererImage)
                .WithEnvironment("FRIENDLY_NAME", "ReeveDlnaIntegrationTest")
                .WithEnvironment("GSTOUT_AUDIOSINK", "fakesink")
                .WithWaitStrategy(Wait.ForUnixContainer()
                    .UntilMessageIsLogged("Ready for rendering", wait => wait.WithTimeout(ReadinessTimeout)))
                .Build();
            await _container.StartAsync().ConfigureAwait(false);
            DescriptionUrl = $"http://{_container.IpAddress}:{RendererPort}/description.xml";

            using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var response = await probe.GetAsync(DescriptionUrl).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            startFailure = ex;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
            await _container.DisposeAsync().ConfigureAwait(false);
    }

    public void SkipIfUnavailable()
    {
        Assert.SkipUnless(dockerAvailable, "No Docker daemon is reachable, so there is no real UPnP renderer to test against.");
        if (startFailure is not null)
            throw new InvalidOperationException(
                $"The {RendererImage} renderer did not start, or its description at '{DescriptionUrl}' did not answer.",
                startFailure);
    }
}
