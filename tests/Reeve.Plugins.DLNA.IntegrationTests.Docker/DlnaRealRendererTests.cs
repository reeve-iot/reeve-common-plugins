using FluentAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.IntegrationTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealRendererCollection : ICollectionFixture<UpnpRendererSimulatorFixture>
{
    public const string Name = "RealRendererCollection";
}

[Collection(RealRendererCollection.Name)]
public sealed class DlnaRealRendererTests(UpnpRendererSimulatorFixture fixture)
{
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        condition().Should().BeTrue("the awaited condition did not become true within the timeout");
    }

    [SkippableFact]
    public async Task Real_gmrender_resurrect_renderer_is_discovered_polled_and_controlled()
    {
        fixture.SkipIfUnavailable();

        var host = new FakePluginHostServices().With<IHttpEgress>(new FakeHttpEgress());
        var config = new Dictionary<string, string>
        {
            ["DiscoveryMode"] = "StaticOnly",
            ["StaticRenderers"] = fixture.DescriptionUrl,
            ["PollIntervalSeconds"] = "1",
        };
        var plugin = new DlnaPlugin(Guid.NewGuid(), config, host);

        await plugin.StartAsync(default);

        try
        {
            await WaitUntilAsync(
                () => host.DeviceEventSink.Discovered.Any(d => d is DiscoveredMediaPlayerDevice),
                TimeSpan.FromSeconds(10));

            var discovered = host.DeviceEventSink.Discovered
                .OfType<DiscoveredMediaPlayerDevice>()
                .First();
            discovered.FriendlyName.Should().Be("ReeveDlnaIntegrationTest",
                "the FRIENDLY_NAME env-var is reflected in the device description");

            await WaitUntilAsync(
                () => host.DeviceEventSink.CanonicalStateChanges.Any(s =>
                    s.State is MediaPlayerDevice m && m.State == MediaPlayerStateTokens.Idle),
                TimeSpan.FromSeconds(10));

            var volumeCmd = DeviceCommand.Single(DeviceType.MediaPlayer,
                DeviceCommandValue.Number("mediaplayer.volume", 42));
            var setVolumeAct = async () => await plugin.SendDeviceCommandAsync(
                discovered.SourceId, volumeCmd, default);
            await setVolumeAct.Should().NotThrowAsync(
                "SetVolume SOAP must succeed against the real gmrender-resurrect renderer");

            var stopCmd = DeviceCommand.Single(DeviceType.MediaPlayer,
                DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Stop));
            var stopAct = async () => await plugin.SendDeviceCommandAsync(
                discovered.SourceId, stopCmd, default);
            await stopAct.Should().NotThrowAsync(
                "Stop SOAP must succeed against the real gmrender-resurrect renderer (idempotent in STOPPED state)");
        }
        finally
        {
            await plugin.StopAsync(default);
        }
    }
}
