using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Diagnostics;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomePluginDiagnosticsTests
{
    private static ESPHomePlugin CreateFreshPlugin()
    {
        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);
        var config = new Dictionary<string, string>
        {
            ["MdnsEnabled"] = "false",
        };
        return new ESPHomePlugin(Guid.NewGuid(), config, hostServices);
    }


    [Fact]
    public async Task CollectAsync_contains_all_three_required_fields()
    {
        var plugin = CreateFreshPlugin();

        var result = await plugin.CollectAsync(CancellationToken.None);

        result.Should().ContainKey("discoveredNodeCount",
            "discoveredNodeCount is a required field");
        result.Should().ContainKey("connectedNodeIds",
            "connectedNodeIds is a required field");
        result.Should().ContainKey("lastDiscoveryAt",
            "lastDiscoveryAt must be present even if null");
    }


    [Fact]
    public async Task CollectAsync_discoveredNodeCount_is_nonnull_integer_zero_on_fresh_plugin()
    {
        var plugin = CreateFreshPlugin();

        var result = await plugin.CollectAsync(CancellationToken.None);

        result["discoveredNodeCount"].Should().NotBeNull(
            "discoveredNodeCount comes from instanceConnections.Count which is always a valid int");
        Convert.ToInt32(result["discoveredNodeCount"]).Should().Be(0,
            "a plugin that has never connected should report zero discovered nodes");
    }


    [Fact]
    public async Task CollectAsync_connectedNodeIds_is_nonnull_enumerable_on_fresh_plugin()
    {
        var plugin = CreateFreshPlugin();

        var result = await plugin.CollectAsync(CancellationToken.None);

        result["connectedNodeIds"].Should().NotBeNull(
            "connectedNodeIds should be an empty list on a fresh plugin, not null");
        result["connectedNodeIds"].Should().BeAssignableTo<System.Collections.IEnumerable>(
            "connectedNodeIds must be enumerable");
    }


    [Fact]
    public void ESPHomePlugin_implements_IPluginDiagnostics()
    {
        var plugin = CreateFreshPlugin();
        plugin.Should().BeAssignableTo<IPluginDiagnostics>(
            "the host collects diagnostics only from plugins that implement IPluginDiagnostics");
    }
}

