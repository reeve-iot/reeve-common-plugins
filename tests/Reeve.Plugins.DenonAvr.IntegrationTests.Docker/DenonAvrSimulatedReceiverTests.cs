using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.DenonAvr.IntegrationTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SimulatedReceiverCollection : ICollectionFixture<DenonAvrSimulatorFixture>
{
    public const string Name = "SimulatedReceiverCollection";
}

[Collection(SimulatedReceiverCollection.Name)]
public sealed class DenonAvrSimulatedReceiverTests(DenonAvrSimulatorFixture fixture)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private sealed class DirectEgress : IHttpEgress
    {
        public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) =>
            new() { Timeout = options?.Timeout ?? TimeSpan.FromSeconds(10) };
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        condition().Should().BeTrue("the awaited condition did not become true within the timeout");
    }

    private static async Task<(DenonAvrPlugin Plugin, FakePluginHostServices Host)> StartAsync(
        SimulatedReceiver receiver, params (string Key, string Value)[] settings)
    {
        await receiver.ResetAsync();
        var config = new Dictionary<string, string>
        {
            ["Host"] = receiver.Address,
            ["Zone2"] = "true",
            ["UseTelnet"] = "false",
            ["PollIntervalSeconds"] = "3600",
        };
        foreach (var (key, value) in settings) config[key] = value;
        var host = new FakePluginHostServices().With<IHttpEgress>(new DirectEgress());
        var plugin = new DenonAvrPlugin(Guid.NewGuid(), config, host);
        await plugin.StartAsync(CancellationToken.None);
        await plugin.TriggerResyncAsync(CancellationToken.None);
        return (plugin, host);
    }

    private static MediaPlayerDevice Latest(FakePluginHostServices host, string sourceId) =>
        (MediaPlayerDevice)host.DeviceEventSink.CanonicalStateChanges.Last(c => c.DeviceSourceId == sourceId).State;

    private static Task SendAsync(DenonAvrPlugin plugin, string sourceId, DeviceCommandValue value) =>
        plugin.SendDeviceCommandAsync(sourceId, DeviceCommand.Single(DeviceType.MediaPlayer, value), CancellationToken.None);

    [Fact]
    public async Task A_2016_receiver_is_found_on_port_8080_and_controlled_in_both_zones()
    {
        fixture.SkipIfUnavailable();
        var receiver = fixture.Heos;
        var (plugin, host) = await StartAsync(receiver);
        await using var _ = plugin;

        host.DeviceEventSink.Discovered.Select(d => d.FriendlyName).Should().Equal("Living Room", "Living Room Zone2");
        Latest(host, "main").State.Should().Be(MediaPlayerStateTokens.Off);

        await SendAsync(plugin, "main", DeviceCommandValue.Toggle("mediaplayer.isOn", true));
        await SendAsync(plugin, "main", DeviceCommandValue.Number("mediaplayer.volume", 45));
        await SendAsync(plugin, "main", DeviceCommandValue.OpenEnum("mediaplayer.source", "Blu-ray"));
        await SendAsync(plugin, "main", DeviceCommandValue.OpenEnum("mediaplayer.soundMode", "MOVIE"));
        await SendAsync(plugin, "main", DeviceCommandValue.Toggle("mediaplayer.isMuted", true));
        await SendAsync(plugin, "zone2", DeviceCommandValue.Toggle("mediaplayer.isOn", true));
        await SendAsync(plugin, "zone2", DeviceCommandValue.OpenEnum("mediaplayer.source", "CD"));
        await SendAsync(plugin, "zone2", DeviceCommandValue.Number("mediaplayer.volume", 25));

        var state = await receiver.StateAsync();
        var main = state.GetProperty("zones")[0];
        main.GetProperty("on").GetBoolean().Should().BeTrue();
        main.GetProperty("decibel").GetDouble().Should().Be(-35);
        main.GetProperty("source").GetString().Should().Be("BD");
        main.GetProperty("mute").GetBoolean().Should().BeTrue();
        state.GetProperty("surround").GetString().Should().Be("Dolby Surround");
        var second = state.GetProperty("zones")[1];
        second.GetProperty("on").GetBoolean().Should().BeTrue();
        second.GetProperty("source").GetString().Should().Be("CD");
        second.GetProperty("volume").GetDouble().Should().Be(25);

        await plugin.TriggerResyncAsync(CancellationToken.None);
        var reported = Latest(host, "main");
        reported.State.Should().Be(MediaPlayerStateTokens.On);
        reported.IsOn.Should().BeTrue();
        reported.Volume.Should().Be(45);
        reported.Source.Should().Be("Blu-ray");
        reported.SoundMode.Should().Be("DOLBY DIGITAL");
        reported.IsMuted.Should().BeTrue();
        Latest(host, "zone2").Source.Should().Be("CD");
        Latest(host, "zone2").Volume.Should().Be(25);
    }

    [Fact]
    public async Task A_change_made_on_the_receiver_arrives_over_telnet_without_a_poll()
    {
        fixture.SkipIfUnavailable();
        var receiver = fixture.Heos;
        var (plugin, host) = await StartAsync(receiver, ("UseTelnet", "true"));
        await using var _ = plugin;
        await WaitUntilAsync(() => plugin.Receiver!.TelnetConnected);

        await receiver.PanelAsync("ZMON", "MV605", "SITV");

        await WaitUntilAsync(() => Latest(host, "main") is { IsOn: true, Volume: 61, Source: "TV Audio" });
    }

    [Fact]
    public async Task A_receiver_on_port_80_reports_what_is_playing_and_skips_tracks()
    {
        fixture.SkipIfUnavailable();
        var receiver = fixture.Port80;
        var (plugin, host) = await StartAsync(receiver, ("Zone3", "true"));
        await using var _ = plugin;
        host.DeviceEventSink.Discovered.Should().HaveCount(3);

        await SendAsync(plugin, "main", DeviceCommandValue.Toggle("mediaplayer.isOn", true));
        await SendAsync(plugin, "main", DeviceCommandValue.OpenEnum("mediaplayer.source", "Internet Radio"));
        await plugin.TriggerResyncAsync(CancellationToken.None);
        Latest(host, "main").State.Should().Be(MediaPlayerStateTokens.Playing);
        Latest(host, "main").MediaTitle.Should().Be("When Your Lover Has Gone");
        Latest(host, "main").MediaArtist.Should().Be("Ben Webster");

        await SendAsync(plugin, "main", DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Next));
        await plugin.TriggerResyncAsync(CancellationToken.None);
        Latest(host, "main").MediaTitle.Should().Be("Blue in Green");

        await SendAsync(plugin, "main", DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Stop));
        await plugin.TriggerResyncAsync(CancellationToken.None);
        Latest(host, "main").State.Should().Be(MediaPlayerStateTokens.Idle);
        Latest(host, "main").MediaTitle.Should().BeNull();

        await SendAsync(plugin, "zone3", DeviceCommandValue.Number("mediaplayer.volume", 12));
        (await receiver.StateAsync()).GetProperty("zones")[2].GetProperty("volume").GetDouble().Should().Be(12);
    }

    [Fact]
    public async Task A_receiver_without_the_command_interface_is_read_and_controlled_through_its_status_documents()
    {
        fixture.SkipIfUnavailable();
        var receiver = fixture.StatusDocuments;
        var (plugin, host) = await StartAsync(receiver);
        await using var _ = plugin;

        host.DeviceEventSink.Discovered.Select(d => d.FriendlyName).Should().Equal("Attic", "Attic Zone2");
        await SendAsync(plugin, "main", DeviceCommandValue.Toggle("mediaplayer.isOn", true));
        await SendAsync(plugin, "main", DeviceCommandValue.OpenEnum("mediaplayer.source", "SAT/CBL"));
        await SendAsync(plugin, "main", DeviceCommandValue.OpenEnum("mediaplayer.soundMode", "GAME"));
        await SendAsync(plugin, "zone2", DeviceCommandValue.Number("mediaplayer.volume", 20));
        await plugin.TriggerResyncAsync(CancellationToken.None);

        var main = Latest(host, "main");
        main.State.Should().Be(MediaPlayerStateTokens.On);
        main.Source.Should().Be("SAT/CBL");
        main.SoundMode.Should().Be("GAME");
        Latest(host, "zone2").Volume.Should().Be(20);
        (await receiver.StateAsync()).GetProperty("requests").EnumerateArray().Select(r => r.GetString())
            .Should().NotContain(r => r!.StartsWith("POST /goform/AppCommand.xml") && !r.Contains("GetFriendlyName"));
    }

    [Fact]
    public async Task A_receiver_that_drops_off_the_network_is_marked_offline_until_it_answers_again()
    {
        fixture.SkipIfUnavailable();
        var receiver = fixture.Heos;
        var (plugin, host) = await StartAsync(receiver);
        await using var _ = plugin;

        await receiver.SetReachableAsync(false);
        await plugin.TriggerResyncAsync(CancellationToken.None);
        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeFalse();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);

        await receiver.SetReachableAsync(true);
        await plugin.TriggerResyncAsync(CancellationToken.None);
        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeTrue();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }
}
