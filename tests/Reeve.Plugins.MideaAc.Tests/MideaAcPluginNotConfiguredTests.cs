using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.MideaAc.Tests;

public class MideaAcPluginNotConfiguredTests
{
    private static MideaAcPlugin NewPlugin(Dictionary<string, string> config)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        return new MideaAcPlugin(Guid.NewGuid(), config, host);
    }

    [Fact]
    public async Task An_instance_created_without_any_configuration_starts_without_throwing()
    {
        var plugin = NewPlugin([]);

        var act = async () => await plugin.StartAsync(CancellationToken.None);

        await act.Should().NotThrowAsync(
            "an unconfigured instance is a workflow state, not a malfunction — throwing here made every " +
            "fresh instance look broken");
    }

    [Fact]
    public async Task It_reports_NotConfigured_with_the_reason_the_operator_can_act_on()
    {
        var plugin = NewPlugin([]);
        await plugin.StartAsync(CancellationToken.None);

        var health = plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("DeviceIp",
            "the card must name the field to fill in, not just say something is wrong");
    }

    [Fact]
    public async Task A_malformed_address_also_reports_NotConfigured_rather_than_throwing()
    {
        var plugin = NewPlugin(new Dictionary<string, string> { ["DeviceIp"] = "192.000.002.033" });

        await plugin.StartAsync(CancellationToken.None);
        var health = plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("leading zero");
    }

    [Fact]
    public async Task Stopping_an_unconfigured_instance_is_a_no_op()
    {
        var plugin = NewPlugin([]);
        await plugin.StartAsync(CancellationToken.None);

        var act = async () => await plugin.StopAsync(CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_configured_instance_still_starts_normally()
    {
        var plugin = NewPlugin(new Dictionary<string, string> { ["DeviceIp"] = "192.0.2.33" });

        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Status.Should().NotBe(PluginHealthStatus.NotConfigured);

        await plugin.StopAsync(CancellationToken.None);
    }
}
