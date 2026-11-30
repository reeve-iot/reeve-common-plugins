using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaVolumeMaxScpdTests
{
    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }
        (await condition()).Should().BeTrue("the awaited condition did not become true within the timeout");
    }

    [Fact]
    public async Task Volume_command_scales_to_the_scpd_reported_max()
    {
        await using var renderer = new MockUpnpRenderer { VolumeMaxScpd = 16, TransportState = "STOPPED" };
        var host = new FakePluginHostServices().With<IHttpEgress>(new FakeHttpEgress());
        var config = new Dictionary<string, string>
        {
            ["DiscoveryMode"] = "StaticOnly",
            ["StaticRenderers"] = renderer.DescriptionUrl,
            ["PollIntervalSeconds"] = "60",
        };
        var plugin = new DlnaPlugin(Guid.NewGuid(), config, host);
        await plugin.StartAsync(default);

        await WaitUntilAsync(async () =>
        {
            var d = await plugin.CollectAsync(default);
            return (int)d["discoveredRendererCount"]! >= 1;
        }, TimeSpan.FromSeconds(5));

        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer,
            DeviceCommandValue.Number("mediaplayer.volume", 50));
        await plugin.SendDeviceCommandAsync("uuid:mock-1", cmd, default);

        renderer.LastSetVolume.Should().Be("8",
            "50% of a device whose RenderingControl max is 16 is 8");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Volume_command_uses_default_100_when_scpd_has_no_range()
    {
        await using var renderer = new MockUpnpRenderer { VolumeMaxScpd = 100, TransportState = "STOPPED" };
        var host = new FakePluginHostServices().With<IHttpEgress>(new FakeHttpEgress());
        var config = new Dictionary<string, string>
        {
            ["DiscoveryMode"] = "StaticOnly",
            ["StaticRenderers"] = renderer.DescriptionUrl,
            ["PollIntervalSeconds"] = "60",
        };
        var plugin = new DlnaPlugin(Guid.NewGuid(), config, host);
        await plugin.StartAsync(default);

        await WaitUntilAsync(async () =>
        {
            var d = await plugin.CollectAsync(default);
            return (int)d["discoveredRendererCount"]! >= 1;
        }, TimeSpan.FromSeconds(5));

        var cmd = DeviceCommand.Single(DeviceType.MediaPlayer,
            DeviceCommandValue.Number("mediaplayer.volume", 50));
        await plugin.SendDeviceCommandAsync("uuid:mock-1", cmd, default);

        renderer.LastSetVolume.Should().Be("50",
            "50% of a device with standard max=100 should produce DesiredVolume=50");

        await plugin.StopAsync(default);
    }
}
