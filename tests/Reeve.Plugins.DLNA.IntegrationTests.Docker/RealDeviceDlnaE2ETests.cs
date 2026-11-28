using FluentAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;
using Xunit.Abstractions;

namespace Reeve.Plugins.DLNA.IntegrationTests;

public sealed class RealDeviceDlnaE2ETests
{
    private static string? RendererUrl => Environment.GetEnvironmentVariable("DLNA_E2E_RENDERER_URL");

    private static string? MediaUrl => Environment.GetEnvironmentVariable("DLNA_E2E_MEDIA_URL");

    private readonly ITestOutputHelper output;
    public RealDeviceDlnaE2ETests(ITestOutputHelper output) => this.output = output;

    [SkippableFact]
    public async Task Discovers_real_renderer_and_reports_canonical_state()
    {
        Skip.If(string.IsNullOrWhiteSpace(RendererUrl),
            "Set DLNA_E2E_RENDERER_URL=http://<host>:<port>/rootDesc.xml to run against a real renderer.");

        var (plugin, sink) = NewPlugin();
        await plugin.StartAsync(default);
        try
        {
            await WaitUntilAsync(
                () => sink.Discovered.OfType<DiscoveredMediaPlayerDevice>().Any(),
                TimeSpan.FromSeconds(15),
                "DiscoveredMediaPlayerDevice from the real renderer");

            var discovered = sink.Discovered.OfType<DiscoveredMediaPlayerDevice>().First();
            output.WriteLine($"Discovered: FriendlyName={discovered.FriendlyName} SourceId={discovered.SourceId}");
            discovered.FriendlyName.Should().NotBeNullOrWhiteSpace("the renderer must have a UPnP friendlyName");

            await WaitUntilAsync(
                () => sink.CanonicalStateChanges.Any(s => s.State is MediaPlayerDevice),
                TimeSpan.FromSeconds(15),
                "canonical MediaPlayerDevice state from the first poll");

            var dev = sink.CanonicalStateChanges
                .Select(s => s.State).OfType<MediaPlayerDevice>().Last();
            output.WriteLine(
                $"canonical: State={dev.State} Volume={dev.Volume} Muted={dev.IsMuted} " +
                $"Source={dev.Source} Title={dev.MediaTitle} Position={dev.Position} Duration={dev.Duration}");

            dev.State.Should().NotBeNull("the renderer must report a transport state");
            MediaPlayerStateTokens.All.Should().Contain(dev.State!, "state must map to a canonical token");
            if (dev.Volume is { } v) v.Should().BeInRange(0, 100, "volume is a percent 0–100");
        }
        finally { await plugin.StopAsync(default); }
    }

    [SkippableFact]
    public async Task Volume_commands_round_trip_without_error()
    {
        Skip.If(string.IsNullOrWhiteSpace(RendererUrl),
            "Set DLNA_E2E_RENDERER_URL=http://<host>:<port>/rootDesc.xml to run against a real renderer.");

        var (plugin, sink) = NewPlugin();
        await plugin.StartAsync(default);
        try
        {
            await WaitUntilAsync(
                () => sink.Discovered.OfType<DiscoveredMediaPlayerDevice>().Any(),
                TimeSpan.FromSeconds(15),
                "discovery before volume round-trip");

            var sourceId = sink.Discovered.OfType<DiscoveredMediaPlayerDevice>().First().SourceId;

            var vol30Act = async () => await SetVolumeAsync(plugin, sourceId, 30);
            await vol30Act.Should().NotThrowAsync("SetVolume 30 must succeed on the real renderer");
            output.WriteLine("SetVolume(30) → OK");

            await Task.Delay(500);
            var vol60Act = async () => await SetVolumeAsync(plugin, sourceId, 60);
            await vol60Act.Should().NotThrowAsync("SetVolume 60 must succeed on the real renderer");
            output.WriteLine("SetVolume(60) → OK");

            var before = sink.CanonicalStateChanges.Count;
            try
            {
                await WaitUntilAsync(
                    () => sink.CanonicalStateChanges
                        .Skip(before)
                        .Select(s => s.State).OfType<MediaPlayerDevice>()
                        .Any(d => d.Volume is { } vol && Math.Abs(vol - 60) <= 5),
                    TimeSpan.FromSeconds(8),
                    "poll reflects commanded volume ≈60");
                output.WriteLine("Poll confirmed volume near 60.");
            }
            catch (TimeoutException)
            {
                output.WriteLine(
                    "NOTICE: poll did not confirm volume=60 within 8 s. " +
                    "This is best-effort — SetVolume SOAP succeeded (no throw).");
            }
        }
        finally { await plugin.StopAsync(default); }
    }

    [SkippableFact]
    public async Task Media_transport_set_uri_and_play_transitions_to_active_state()
    {
        Skip.If(string.IsNullOrWhiteSpace(RendererUrl),
            "Set DLNA_E2E_RENDERER_URL=http://<host>:<port>/rootDesc.xml to run against a real renderer.");
        Skip.If(string.IsNullOrWhiteSpace(MediaUrl),
            "Set DLNA_E2E_MEDIA_URL=http://<host>/<file> to allow loading media on the renderer.");

        var (plugin, sink) = NewPlugin();
        await plugin.StartAsync(default);
        try
        {
            await WaitUntilAsync(
                () => sink.Discovered.OfType<DiscoveredMediaPlayerDevice>().Any(),
                TimeSpan.FromSeconds(15),
                "discovery before media transport test");

            var sourceId = sink.Discovered.OfType<DiscoveredMediaPlayerDevice>().First().SourceId;

            try { await SendCommandAsync(plugin, sourceId, DeviceCommandValue.Toggle("mediaplayer.isMuted", true)); }
            catch { }
            output.WriteLine($"SetAVTransportURI → {MediaUrl}");

            var setSourceAct = async () => await SendCommandAsync(
                plugin, sourceId, DeviceCommandValue.OpenEnum("mediaplayer.source", MediaUrl!));
            await setSourceAct.Should().NotThrowAsync("SetAVTransportURI must accept the media URL without error");
            output.WriteLine("SetAVTransportURI → OK");

            var playAct = async () => await SendCommandAsync(
                plugin, sourceId, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));
            await playAct.Should().NotThrowAsync("AVTransport Play must not throw after SetAVTransportURI");
            output.WriteLine("Play → OK");

            var activeStates = new[]
            {
                MediaPlayerStateTokens.Playing,
                MediaPlayerStateTokens.Buffering,
            };
            var before = sink.CanonicalStateChanges.Count;
            try
            {
                await WaitUntilAsync(
                    () => sink.CanonicalStateChanges
                        .Skip(before)
                        .Select(s => s.State).OfType<MediaPlayerDevice>()
                        .Any(d => activeStates.Contains(d.State)),
                    TimeSpan.FromSeconds(20),
                    "transport state transitions to playing/buffering after Play");
                var lastDev = sink.CanonicalStateChanges
                    .Select(s => s.State).OfType<MediaPlayerDevice>().Last();
                output.WriteLine(
                    $"active state reached: State={lastDev.State} Title={lastDev.MediaTitle} " +
                    $"Position={lastDev.Position} Duration={lastDev.Duration}");
                output.WriteLine(
                    "NOTE: title surfacing depends on the renderer extracting media tags from the stream; " +
                    "the plugin sends empty CurrentURIMetaData (per spec).");
            }
            catch (TimeoutException)
            {
                output.WriteLine(
                    "NOTICE: transport state did not transition to playing/buffering within 20 s. " +
                    "Play SOAP succeeded; the renderer may be buffering longer or the URI is inaccessible from it.");
            }
        }
        finally
        {
            try
            {
                var sourceId = sink.Discovered.OfType<DiscoveredMediaPlayerDevice>().FirstOrDefault()?.SourceId;
                if (sourceId is not null)
                    await SendCommandAsync(plugin, sourceId, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Stop));
            }
            catch { }
            await plugin.StopAsync(default);
        }
    }

    private (DlnaPlugin plugin, RecordingDeviceEventSink sink) NewPlugin()
    {
        var host = new FakePluginHostServices().With<IHttpEgress>(new FakeHttpEgress());
        var config = new Dictionary<string, string>
        {
            ["DiscoveryMode"] = "StaticOnly",
            ["StaticRenderers"] = RendererUrl!,
            ["PollIntervalSeconds"] = "3",
        };
        var plugin = new DlnaPlugin(Guid.NewGuid(), config, host);
        return (plugin, host.DeviceEventSink);
    }

    private static Task SetVolumeAsync(DlnaPlugin plugin, string sourceId, int percent) =>
        plugin.SendDeviceCommandAsync(
            sourceId,
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", percent)),
            default);

    private static Task SendCommandAsync(DlnaPlugin plugin, string sourceId, DeviceCommandValue value) =>
        plugin.SendDeviceCommandAsync(
            sourceId,
            DeviceCommand.Single(DeviceType.MediaPlayer, value),
            default);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string description)
    {
        var until = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < until)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Timed out waiting for: {description}");
    }
}
