using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.DenonAvr.Tests;

internal static class TestHost
{
    public const int MoreThanTheReadingsOfAStart = 4;

    public static Task NextReadingAsync(this FakeReceiver receiver) =>
        receiver.NextRequestAsync(r => r.Body is { } body && body.Contains("GetDeletedSource", StringComparison.Ordinal));

    public static Dictionary<string, string> Config(params (string Key, string Value)[] settings)
    {
        var config = new Dictionary<string, string>
        {
            ["Host"] = "192.0.2.40",
            ["UseTelnet"] = "false",
            ["PollIntervalSeconds"] = "3600",
        };
        foreach (var (key, value) in settings) config[key] = value;
        return config;
    }

    public static Task<(DenonAvrPlugin Plugin, FakePluginHostServices Host)> StartAsync(
        FakeReceiver receiver, params (string Key, string Value)[] settings) =>
        StartAsync(receiver, TimeSpan.Zero, settings);

    public static async Task<(DenonAvrPlugin Plugin, FakePluginHostServices Host)> StartAsync(
        FakeReceiver receiver, TimeSpan window, params (string Key, string Value)[] settings)
    {
        var host = new FakePluginHostServices().With<IHttpEgress>(receiver);
        var plugin = new DenonAvrPlugin(Guid.NewGuid(), Config(settings), host)
        {
            ReadingGap = TimeSpan.Zero,
            ConfirmationLifetime = TimeSpan.Zero,
            SoundModeRecheck = TimeSpan.Zero,
            SoundModeWindow = window,
            PowerOnSoundModeWindow = window,
            SoundModeSettleTime = TimeSpan.Zero,
        };
        await plugin.StartAsync(CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);
        return (plugin, host);
    }

    public static async Task<(DenonAvrPlugin Plugin, FakePluginHostServices Host)> StartTimedAsync(
        FakeReceiver receiver, TimeProvider clock)
    {
        var host = new FakePluginHostServices().With<IHttpEgress>(receiver);
        var plugin = new DenonAvrPlugin(Guid.NewGuid(), Config(), host)
        {
            Clock = clock,
            ReadingGap = TimeSpan.Zero,
            ConfirmationLifetime = TimeSpan.Zero,
        };
        await plugin.StartAsync(CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);
        return (plugin, host);
    }

    public static MediaPlayerDevice Latest(this FakePluginHostServices host, string sourceId) =>
        (MediaPlayerDevice)host.DeviceEventSink.CanonicalStateChanges.Last(c => c.DeviceSourceId == sourceId).State;

    public static DiscoveredMediaPlayerDevice Discovered(this FakePluginHostServices host, string sourceId) =>
        host.DeviceEventSink.Discovered.OfType<DiscoveredMediaPlayerDevice>().Last(d => d.SourceId == sourceId);

    public static DeviceCommand Command(DeviceCommandValue value) => DeviceCommand.Single(DeviceType.MediaPlayer, value);
}
