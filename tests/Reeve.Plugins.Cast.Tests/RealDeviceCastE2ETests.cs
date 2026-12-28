using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class RealDeviceCastE2ETests
{
    private static string? Host => Environment.GetEnvironmentVariable("CAST_E2E_HOST");
    private static int Port =>
        int.TryParse(Environment.GetEnvironmentVariable("CAST_E2E_PORT"), out var p) ? p : 8009;
    private const string SourceId = "real-cast";

    private readonly ITestOutputHelper output;
    public RealDeviceCastE2ETests(ITestOutputHelper output) => this.output = output;

    [Fact]
    public async Task Connects_online_and_ingests_canonical_mediaplayer_state()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(Host), "Set CAST_E2E_HOST=<device-ip> to run real-device tests.");
        var (plugin, events) = NewPlugin();
        await plugin.StartAsync(default);
        try
        {
            await plugin.ConnectToDeviceAsync(SourceId, Host!, Port, "Real Cast");

            await WaitUntilAsync(() => LatestDevice(events) is not null, TimeSpan.FromSeconds(15),
                "first canonical MediaPlayerDevice from the real device");

            SawAvailability(events, online: true).Should().BeTrue("the device must be reported ONLINE");

            var dev = LatestDevice(events)!;
            output.WriteLine(
                $"canonical: State={dev.State} Volume={dev.Volume} Muted={dev.IsMuted} Source={dev.Source} " +
                $"Title={dev.MediaTitle} Artist={dev.MediaArtist} Position={dev.Position} Duration={dev.Duration}");

            dev.Online.Should().BeTrue();
            dev.State.Should().NotBeNull();
            MediaPlayerStateTokens.All.Should().Contain(dev.State!, "State must map to a canonical token");
            if (dev.Volume is { } v) v.Should().BeInRange(0, 100);
            (dev.Source ?? string.Empty).Should().NotContain("Backdrop");
        }
        finally { await plugin.StopAsync(default); }
    }

    [Fact]
    public async Task Sustains_connection_across_heartbeats_proving_pong()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(Host), "Set CAST_E2E_HOST=<device-ip> to run real-device tests.");
        var (plugin, events) = NewPlugin(heartbeatSeconds: 2);
        await plugin.StartAsync(default);
        try
        {
            await plugin.ConnectToDeviceAsync(SourceId, Host!, Port, "Real Cast");
            await WaitUntilAsync(() => SawAvailability(events, online: true), TimeSpan.FromSeconds(15),
                "initial availability=true");

            await Task.Delay(TimeSpan.FromSeconds(12));

            SawAvailability(events, online: false).Should().BeFalse(
                "a correctly PING/PONG-ing sender keeps the idle CASTV2 socket alive");

            var collected = await plugin.CollectAsync(default);
            ((string[])collected["connectedDeviceIds"]!).Should().Contain(SourceId,
                "the device must still be connected after sustained heartbeats");
            output.WriteLine($"still connected after 12s; health={plugin.GetHealth().Status}");
        }
        finally { await plugin.StopAsync(default); }
    }

    [Fact]
    public async Task Volume_command_round_trips_through_the_real_device()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(Host), "Set CAST_E2E_HOST=<device-ip> to run real-device tests.");
        var (plugin, events) = NewPlugin();
        await plugin.StartAsync(default);
        try
        {
            await plugin.ConnectToDeviceAsync(SourceId, Host!, Port, "Real Cast");
            await WaitUntilAsync(() => LatestDevice(events)?.Volume is not null, TimeSpan.FromSeconds(15),
                "initial volume report");

            var initial = LatestDevice(events)!.Volume!.Value;
            var target = initial <= 15 ? 25 : 10;
            output.WriteLine($"initial volume={initial}; commanding {target}");

            events.ClearReceivedCalls();
            await SetVolumeAsync(plugin, target);
            await WaitUntilAsync(
                () => AnyDevice(events, d => d.Volume is { } cur && Math.Abs(cur - target) <= 3),
                TimeSpan.FromSeconds(12),
                $"device echoes the commanded volume (≈{target})");
            output.WriteLine("device echoed the commanded volume");

            events.ClearReceivedCalls();
            await SetVolumeAsync(plugin, initial);
            await WaitUntilAsync(
                () => AnyDevice(events, d => d.Volume == initial),
                TimeSpan.FromSeconds(8),
                "original volume restored");
        }
        finally { await plugin.StopAsync(default); }
    }

    [Fact]
    public async Task Media_transport_play_pause_seek_via_plugin_against_real_device()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(Host), "Set CAST_E2E_HOST=<device-ip> to run real-device tests.");
        Assert.SkipWhen(Environment.GetEnvironmentVariable("CAST_E2E_MEDIA") != "1",
            "Set CAST_E2E_MEDIA=1 to allow launching media on the device.");

        var testStream = Environment.GetEnvironmentVariable("CAST_E2E_MEDIA_URL");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(testStream),
            "Set CAST_E2E_MEDIA_URL to an mp4 the device can fetch (ideally a LAN, Range-capable URL).");

        var (plugin, events) = NewPlugin();
        await plugin.StartAsync(default);
        var loader = new CastChannelClient(Host!, Port, heartbeatSeconds: 5, NullLogger.Instance);
        int? originalVolume = null;
        try
        {
            await plugin.ConnectToDeviceAsync(SourceId, Host!, Port, "Real Cast");
            await WaitUntilAsync(() => LatestDevice(events)?.Volume is not null, TimeSpan.FromSeconds(15),
                "plugin connected");
            originalVolume = LatestDevice(events)!.Volume;
            await SetVolumeAsync(plugin, 0);

            await loader.StartAsync(default);
            await WaitUntilAsync(() => loader.IsConnected, TimeSpan.FromSeconds(10), "loader socket connected");
            await loader.SendReceiverAsync("""{"type":"LAUNCH","appId":"CC1AD845","requestId":1}""", default);
            await WaitUntilAsync(() => loader.MediaTransportId is not null, TimeSpan.FromSeconds(20),
                "Default Media Receiver launched (transportId bound)");
            await loader.SendMediaAsync(
                "{\"type\":\"LOAD\",\"requestId\":2,\"autoplay\":true,\"media\":{\"contentId\":\"" + testStream +
                "\",\"streamType\":\"BUFFERED\",\"contentType\":\"video/mp4\"}}",
                default);

            await WaitUntilAsync(() => AnyDevice(events, d => d.State == MediaPlayerStateTokens.Playing),
                TimeSpan.FromSeconds(30), "plugin observes PLAYING media");
            output.WriteLine("media playing; driving transport via plugin");

            events.ClearReceivedCalls();
            await SendMediaCommandAsync(plugin, DeviceCommandValue.Enum("mediaplayer.command", "pause"));
            await WaitUntilAsync(() => AnyDevice(events, d => d.State == MediaPlayerStateTokens.Paused),
                TimeSpan.FromSeconds(15), "PAUSE took effect on the real device");

            events.ClearReceivedCalls();
            await SendMediaCommandAsync(plugin, DeviceCommandValue.Enum("mediaplayer.command", "play"));
            await WaitUntilAsync(() => AnyDevice(events, d => d.State == MediaPlayerStateTokens.Playing),
                TimeSpan.FromSeconds(15), "PLAY took effect on the real device");

            events.ClearReceivedCalls();
            await SendMediaCommandAsync(plugin, DeviceCommandValue.Number("mediaplayer.position", 60));
            await WaitUntilAsync(() => AnyDevice(events, d => d.Position is { } p && Math.Abs(p - 60) <= 8),
                TimeSpan.FromSeconds(15), "SEEK to ~60s took effect on the real device");

            output.WriteLine("play/pause/seek all validated end-to-end on the real device");
        }
        finally
        {
            try { await SendMediaCommandAsync(plugin, DeviceCommandValue.Enum("mediaplayer.command", "stop")); }
            catch { }
            if (originalVolume is { } ov) { try { await SetVolumeAsync(plugin, ov); } catch { } }
            await loader.DisposeAsync();
            await plugin.StopAsync(default);
        }
    }

    private static (CastPlugin plugin, IDeviceEventSink events) NewPlugin(int heartbeatSeconds = 5)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.Logger.Returns(NullLogger.Instance);
        var events = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(events);
        var plugin = new CastPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string>
            {
                ["MdnsEnabled"] = "false",
                ["HeartbeatSeconds"] = heartbeatSeconds.ToString(),
            },
            host);
        return (plugin, events);
    }

    private static Task SetVolumeAsync(CastPlugin plugin, int percent) =>
        plugin.SendDeviceCommandAsync(
            SourceId,
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", percent)),
            default);

    private static Task SendMediaCommandAsync(CastPlugin plugin, DeviceCommandValue value) =>
        plugin.SendDeviceCommandAsync(
            SourceId, DeviceCommand.Single(DeviceType.MediaPlayer, value), default);

    private static MediaPlayerDevice? LatestDevice(IDeviceEventSink events) => Devices(events).LastOrDefault();

    private static bool AnyDevice(IDeviceEventSink events, Func<MediaPlayerDevice, bool> predicate) =>
        Devices(events).Any(predicate);

    private static IEnumerable<MediaPlayerDevice> Devices(IDeviceEventSink events) =>
        events.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync))
            .SelectMany(c => c.GetArguments().OfType<CanonicalDevice>())
            .OfType<MediaPlayerDevice>();

    private static bool SawAvailability(IDeviceEventSink events, bool online) =>
        events.ReceivedCalls().Any(c =>
            c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceAvailabilityChangedAsync)
            && c.GetArguments() is { } a && a.Length >= 2 && (string?)a[0] == SourceId && a[1] is bool b && b == online);

    private static async Task WaitUntilAsync(Func<bool> cond, TimeSpan timeout, string description)
    {
        var until = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < until)
        {
            if (cond()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Timed out waiting for: {description}");
    }
}
