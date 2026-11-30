using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Plugins.UniFi;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.UniFi.Tests;

public sealed class UniFiPluginDiscoveryTests
{
    [Fact]
    public void ProviderType_is_unifi()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(Substitute.For<ILogger>());
        var plugin = new UniFiPlugin(Guid.NewGuid(), new Dictionary<string, string>(), host);

        plugin.ProviderType.Should().Be("unifi");
    }

    [Fact]
    public async Task DiscoverAsync_unconfigured_returns_empty_without_requesting_egress()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(Substitute.For<ILogger>());
        var plugin = new UniFiPlugin(Guid.NewGuid(), new Dictionary<string, string>(), host);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().BeEmpty();
        host.DidNotReceive().TryGet<IHttpEgress>();
    }

    [Fact]
    public async Task DiscoverAsync_configured_but_no_egress_returns_empty()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(Substitute.For<ILogger>());
        host.TryGet<IHttpEgress>().Returns((IHttpEgress?)null);
        var config = new Dictionary<string, string>
        {
            ["ControllerUrl"] = "https://192.168.1.1",
            ["ApiKey"] = "secret-key",
        };
        var plugin = new UniFiPlugin(Guid.NewGuid(), config, host);

        var result = await plugin.DiscoverAsync(CancellationToken.None);

        result.Should().BeEmpty();
        host.Received().TryGet<IHttpEgress>();
    }
}
