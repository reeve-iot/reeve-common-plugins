using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaMvpIntegrationTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        condition().Should().BeTrue("the awaited condition did not become true within the timeout");
    }

    [Fact]
    public async Task Static_renderer_is_discovered_polled_and_controlled_end_to_end()
    {
        await using var renderer = new MockUpnpRenderer { Volume = 55, TransportState = "PLAYING" };
        var host = new FakePluginHostServices().With<IHttpEgress>(new FakeHttpEgress());
        var config = new Dictionary<string, string>
        {
            ["DiscoveryMode"] = "StaticOnly",
            ["StaticRenderers"] = renderer.DescriptionUrl,
            ["PollIntervalSeconds"] = "1",
        };
        var plugin = new DlnaPlugin(Guid.NewGuid(), config, host);

        await plugin.StartAsync(default);

        await WaitUntilAsync(
            () => host.DeviceEventSink.Discovered.Any(d => d is DiscoveredMediaPlayerDevice),
            TimeSpan.FromSeconds(5));
        await WaitUntilAsync(
            () => host.DeviceEventSink.CanonicalStateChanges.Any(s =>
                s.State is MediaPlayerDevice m && m.State == MediaPlayerStateTokens.Playing && m.Volume == 55),
            TimeSpan.FromSeconds(5));

        var play = DeviceCommand.Single(DeviceType.MediaPlayer,
            DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));
        await plugin.SendDeviceCommandAsync("uuid:mock-1", play, default);

        renderer.ReceivedActions.Should().Contain(a => a.Contains("AVTransport:1#Play"));

        await plugin.StopAsync(default);
    }
}
