using AwesomeAssertions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaStartupLoggingTests
{
    [Fact]
    public async Task A_default_single_node_configuration_starts_without_a_warning()
    {
        var logger = new WarningRecorder();
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(logger);
        host.TryGet<IHttpEgress>().Returns(new FakeHttpEgress());
        host.TryGet<IPluginConnectionOwnership>().Returns(new FakeOwnership(granted: true));

        var plugin = new DlnaPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["DiscoveryMode"] = "StaticOnly" }, host);
        await plugin.StartAsync(default);
        await plugin.StopAsync(default);

        logger.Warnings.Should().BeEmpty("a plugin with no renderer yet has nothing to warn about");
    }
}
