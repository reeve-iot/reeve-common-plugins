using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaDiagnosticsTests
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
    public async Task Diagnostics_report_each_polled_renderer_with_its_online_state_and_transport()
    {
        await using var renderer = new MockUpnpRenderer { TransportState = "PLAYING" };
        var host = new FakePluginHostServices().With<IHttpEgress>(new FakeHttpEgress());
        var config = new Dictionary<string, string>
        {
            ["DiscoveryMode"] = "StaticOnly",
            ["StaticRenderers"] = renderer.DescriptionUrl,
            ["PollIntervalSeconds"] = "60",
        };
        var plugin = new DlnaPlugin(Guid.NewGuid(), config, host);
        await plugin.StartAsync(default);

        await WaitUntilAsync(async () => (int)(await plugin.CollectAsync(default))["onlineRendererCount"]! == 1, TimeSpan.FromSeconds(5));
        var diag = await plugin.CollectAsync(default);

        ((int)diag["discoveredRendererCount"]!).Should().Be(1);
        diag.ContainsKey("lastSsdpScanAt").Should().BeTrue("lastSsdpScanAt must always be emitted");

        var renderers = (Dictionary<string, Dictionary<string, object?>>)diag["renderers"]!;
        renderers.Should().ContainKey("uuid:mock-1");
        var perRenderer = renderers["uuid:mock-1"];
        ((bool)perRenderer["online"]!).Should().BeTrue();
        perRenderer["transport"].Should().Be(MediaPlayerStateTokens.Playing);

        await plugin.StopAsync(default);
    }
}
