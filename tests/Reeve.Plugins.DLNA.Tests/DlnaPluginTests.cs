using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaPluginTests
{
    private static Dictionary<string, string> Config() => new()
    {
        ["DiscoveryMode"] = "StaticOnly",
        ["ScanIntervalMinutes"] = "5",
        ["PollIntervalSeconds"] = "10",
    };

    [Fact]
    public async Task Typed_command_for_unconnected_renderer_throws()
    {
        var host = new FakePluginHostServices().With<IHttpEgress>(new FakeHttpEgress());
        var plugin = new DlnaPlugin(Guid.NewGuid(), Config(), host);
        await plugin.StartAsync(default);

        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer,
            DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));

        var act = () => plugin.SendDeviceCommandAsync("uuid:absent", cmd, default);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not connected on this replica*");
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Health_is_degraded_when_a_renderer_is_offline()
    {
        var host = new FakePluginHostServices().With<IHttpEgress>(new FakeHttpEgress());
        var plugin = new DlnaPlugin(Guid.NewGuid(), Config(), host);
        await plugin.StartAsync(default);

        var desc = new RendererDescription("uuid:dead", "Dead",
            "http://127.0.0.1:1/rootDesc.xml", "http://127.0.0.1:1/AVTransport/control", "");
        await plugin.ConnectToDeviceAsync(desc, volumeMax: 100);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        await plugin.StopAsync(default);
    }
}
