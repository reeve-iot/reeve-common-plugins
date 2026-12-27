using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.Sonos.IntegrationTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SonosSimulatorCollection : ICollectionFixture<SonosSimulatorFixture>
{
    public const string Name = "SonosSimulatorCollection";
}

[Collection(SonosSimulatorCollection.Name)]
public sealed class SonosHouseholdTests(SonosSimulatorFixture simulator)
{
    private const string LivingRoom = "RINCON_5E0053000101400";
    private const string Kitchen = "RINCON_5E0053000201400";
    private const string Office = "RINCON_5E0053000301400";
    private const string Patio = "RINCON_5E0053000401400";
    private const string Bedroom = "RINCON_5E0053000501400";
    private const string Sub = "RINCON_5E0053000601400";

    private static readonly string[] Favorites = ["Radio Paradise", "Evening Jazz", "The Hobbit"];
    private static readonly string[] Rooms = [LivingRoom, Kitchen, Office, Patio, Bedroom];

    private sealed class RealHttpEgress : IHttpEgress
    {
        public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) =>
            new() { Timeout = options?.Timeout ?? TimeSpan.FromSeconds(10) };
    }

    private sealed class Session(PluginHarness harness, FakePluginHostServices host, IInputPlugin plugin) : IAsyncDisposable
    {
        public IInputPlugin Plugin => plugin;
        public FakePluginHostServices Host => host;

        public MediaPlayerDevice State(string uid) =>
            (MediaPlayerDevice)host.DeviceEventSink.CanonicalStateChanges.Last(c => c.DeviceSourceId == uid).State;

        public IReadOnlyList<string> Sources(string uid) =>
            host.DeviceEventSink.CapabilityChanges.Last(c => c.DeviceSourceId == uid).Descriptor.Capabilities
                .Single(c => c.Key == "mediaplayer.source").AllowedTokens!;

        public Task SendAsync(string uid, DeviceCommandValue value) =>
            plugin.SendDeviceCommandAsync(uid, DeviceCommand.Single(DeviceType.MediaPlayer, value), default);

        public async ValueTask DisposeAsync()
        {
            await harness.DisposeAsync();
            host.Dispose();
        }
    }

    private static string PluginDll()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = output.Parent!.Name;
        var repository = output.Parent.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(repository, "src", "Reeve.Plugins.Sonos", "bin", configuration, output.Name, "Reeve.Plugins.Sonos.dll");
    }

    private async Task<Session> StartAsync()
    {
        simulator.SkipIfUnavailable();
        await simulator.ResetAsync();

        var harness = new PluginHarness();
        var host = new FakePluginHostServices().With<IHttpEgress>(new RealHttpEgress());
        var plugin = await harness.StartAsync(PluginDll(), new Dictionary<string, string>
        {
            ["DiscoveryMode"] = "StaticOnly",
            ["StaticSpeakers"] = simulator.StaticSpeaker,
            ["PollIntervalSeconds"] = "3600",
        }, host);
        var session = new Session(harness, host, (IInputPlugin)plugin);

        await WaitUntilAsync(() => Rooms.All(uid => host.DeviceEventSink.CanonicalStateChanges.Any(c => c.DeviceSourceId == uid)));
        return session;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
            await Task.Delay(50, timeout.Token);
    }

    private static string? Vendor(MediaPlayerDevice device, string key) =>
        device.UnmappedProperties?.FirstOrDefault(p => p.Key == key)?.CurrentValue;

    [Fact]
    public async Task One_speaker_address_yields_every_visible_room_as_a_media_player()
    {
        await using var session = await StartAsync();

        session.Host.DeviceEventSink.Discovered.OfType<DiscoveredMediaPlayerDevice>()
            .Select(d => (d.SourceId, d.FriendlyName)).Should().BeEquivalentTo(
            [
                (LivingRoom, "Living Room"), (Kitchen, "Kitchen"), (Office, "Office"), (Patio, "Patio"), (Bedroom, "Bedroom"),
            ]);
        session.Host.DeviceEventSink.Discovered.Should().NotContain(d => d.SourceId == Sub, "a bonded subwoofer is not a room");
        session.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_group_coordinator_playing_from_its_queue_is_read_completely()
    {
        await using var session = await StartAsync();

        var living = session.State(LivingRoom);
        living.Should().BeEquivalentTo(new
        {
            FriendlyName = "Living Room", Online = true, State = MediaPlayerStateTokens.Playing, Volume = 22, IsMuted = false,
            Source = (string?)null, MediaTitle = "Blue in Green", MediaArtist = "Miles Davis", Position = 75d, Duration = 337d,
        });
        Vendor(living, "sonos.album").Should().Be("Kind of Blue");
        Vendor(living, "sonos.queuePosition").Should().Be("2");
        Vendor(living, "sonos.shuffle").Should().Be("true");
        Vendor(living, "sonos.repeat").Should().Be("off");
        Vendor(living, "sonos.groupCoordinator").Should().Be("Living Room");
        Vendor(living, "sonos.groupMembers").Should().Be("""["Living Room","Kitchen"]""");
        Vendor(living, "sonos.batteryLevel").Should().BeNull();
        session.Sources(LivingRoom).Should().Equal(["TV", .. Favorites]);
    }

    [Fact]
    public async Task A_group_member_shows_the_groups_media_with_its_own_volume_and_the_coordinators_inputs()
    {
        await using var session = await StartAsync();

        var kitchen = session.State(Kitchen);
        kitchen.Should().BeEquivalentTo(new
        {
            FriendlyName = "Kitchen", State = MediaPlayerStateTokens.Playing, Volume = 15, IsMuted = true,
            MediaTitle = "Blue in Green", MediaArtist = "Miles Davis", Position = 75d, Duration = 337d,
        });
        Vendor(kitchen, "sonos.groupCoordinator").Should().Be("Living Room");
        session.Sources(Kitchen).Should().Equal(["TV", .. Favorites]);
    }

    [Fact]
    public async Task A_radio_stream_a_paused_battery_speaker_and_an_idle_speaker_are_read_as_they_are()
    {
        await using var session = await StartAsync();

        var office = session.State(Office);
        office.Should().BeEquivalentTo(new
        {
            State = MediaPlayerStateTokens.Playing, Volume = 40, IsMuted = false, Source = (string?)null,
            MediaTitle = "Weird Fishes / Arpeggi", MediaArtist = "Radiohead", Position = 161d, Duration = (double?)null,
        });
        Vendor(office, "sonos.repeat").Should().Be("off");
        session.Sources(Office).Should().Equal(["Line-in", .. Favorites]);

        var patio = session.State(Patio);
        patio.Should().BeEquivalentTo(new
        {
            State = MediaPlayerStateTokens.Paused, Volume = 8, MediaTitle = "Feeling Good", MediaArtist = "Nina Simone",
            Position = 0d, Duration = 174d,
        });
        Vendor(patio, "sonos.album").Should().Be("I Put a Spell on You");
        Vendor(patio, "sonos.repeat").Should().Be("one");
        Vendor(patio, "sonos.batteryLevel").Should().Be("76");
        Vendor(patio, "sonos.powerSource").Should().Be("SONOS_CHARGING_RING");
        Vendor(patio, "sonos.charging").Should().Be("true");
        session.Sources(Patio).Should().Equal(Favorites);

        var bedroom = session.State(Bedroom);
        bedroom.Should().BeEquivalentTo(new
        {
            State = MediaPlayerStateTokens.Idle, Volume = 30, IsMuted = false, Source = (string?)null,
            MediaTitle = (string?)null, MediaArtist = (string?)null, Position = (double?)null, Duration = (double?)null,
        });
        session.Sources(Bedroom).Should().Equal(["Line-in", "TV", .. Favorites]);
    }

    [Fact]
    public async Task Transport_commands_to_a_member_act_on_the_group_and_volume_acts_on_the_member()
    {
        await using var session = await StartAsync();

        await session.SendAsync(Kitchen, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Pause));
        session.State(Kitchen).State.Should().Be(MediaPlayerStateTokens.Paused);

        await session.SendAsync(Kitchen, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Pause));
        session.State(Kitchen).State.Should().Be(MediaPlayerStateTokens.Paused, "pausing a paused group is refused by the speaker and forgiven");

        await session.SendAsync(Kitchen, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Next));
        await session.SendAsync(Kitchen, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));
        await session.SendAsync(Kitchen, DeviceCommandValue.Number("mediaplayer.position", 125));
        await session.SendAsync(Kitchen, DeviceCommandValue.Number("mediaplayer.volume", 41));
        await session.SendAsync(Kitchen, DeviceCommandValue.Toggle("mediaplayer.isMuted", false));

        session.State(Kitchen).Should().BeEquivalentTo(new
        {
            State = MediaPlayerStateTokens.Playing, MediaTitle = "All Blues", Position = 125d, Duration = 693d, Volume = 41, IsMuted = false,
        });
        (await simulator.CommandsAsync()).Select(c => (c.Speaker, c.Action)).Should().Equal(
            (LivingRoom, "Pause"), (LivingRoom, "Pause"), (LivingRoom, "Next"), (LivingRoom, "Play"), (LivingRoom, "Seek"),
            (Kitchen, "SetVolume"), (Kitchen, "SetMute"));

        await session.Plugin.TriggerResyncAsync(default);
        session.State(LivingRoom).Should().BeEquivalentTo(new { MediaTitle = "All Blues", Position = 125d, Volume = 22 });
    }

    [Fact]
    public async Task Inputs_and_favourites_are_selected_as_sources()
    {
        await using var session = await StartAsync();

        await session.SendAsync(Bedroom, DeviceCommandValue.OpenEnum("mediaplayer.source", "TV"));
        await session.SendAsync(Bedroom, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));
        session.State(Bedroom).Should().BeEquivalentTo(new
        {
            State = MediaPlayerStateTokens.Playing, Source = "TV", MediaTitle = "TV", Position = (double?)null,
        });

        await session.SendAsync(Bedroom, DeviceCommandValue.OpenEnum("mediaplayer.source", "Line-in"));
        session.State(Bedroom).Source.Should().Be("Line-in");

        await session.SendAsync(Bedroom, DeviceCommandValue.OpenEnum("mediaplayer.source", "Radio Paradise"));
        session.State(Bedroom).Should().BeEquivalentTo(new { State = MediaPlayerStateTokens.Playing, Source = (string?)null });

        await session.SendAsync(Patio, DeviceCommandValue.OpenEnum("mediaplayer.source", "Evening Jazz"));
        var patio = session.State(Patio);
        patio.Should().BeEquivalentTo(new
        {
            State = MediaPlayerStateTokens.Playing, MediaTitle = "Evening Jazz - track 1", MediaArtist = "Simulated Artist",
        });
        Vendor(patio, "sonos.album").Should().Be("Evening Jazz");

        var refused = () => session.SendAsync(Patio, DeviceCommandValue.OpenEnum("mediaplayer.source", "TV"));
        await refused.Should().ThrowAsync<InvalidOperationException>("a Move has no TV input");

        var commands = await simulator.CommandsAsync();
        commands.Where(c => c.Speaker == Bedroom).Select(c => c.Args.GetValueOrDefault("CurrentURI") ?? c.Action).Should().Equal(
            $"x-sonos-htastream:{Bedroom}:spdif", "Play", $"x-rincon-stream:{Bedroom}",
            "x-sonosapi-stream:s13606?sid=254&flags=8224&sn=0", "Play");
        commands.Where(c => c.Speaker == Patio).Select(c => c.Action).Should().Equal(
            "RemoveAllTracksFromQueue", "AddURIToQueue", "SetAVTransportURI", "Seek", "Play");
    }

    [Fact]
    public async Task A_regrouping_in_the_household_shows_on_the_next_read()
    {
        await using var session = await StartAsync();

        await simulator.PatchAsync(new JsonObject
        {
            ["groups"] = new JsonArray(
                Group(LivingRoom, LivingRoom, Sub), Group(Office, Office, Kitchen), Group(Patio, Patio), Group(Bedroom, Bedroom)),
            ["transports"] = new JsonObject { [Kitchen] = new JsonObject { ["uri"] = $"x-rincon:{Office}" } },
        });
        await session.Plugin.TriggerResyncAsync(default);

        var kitchen = session.State(Kitchen);
        kitchen.MediaArtist.Should().Be("Radiohead");
        Vendor(kitchen, "sonos.groupCoordinator").Should().Be("Office");
        Vendor(kitchen, "sonos.groupMembers").Should().Be("""["Office","Kitchen"]""");
        Vendor(session.State(LivingRoom), "sonos.groupMembers").Should().Be("""["Living Room"]""");
        session.Sources(Kitchen).Should().Equal(["Line-in", .. Favorites]);

        static JsonObject Group(string coordinator, params string[] members) => new()
        {
            ["coordinator"] = coordinator,
            ["members"] = new JsonArray(members.Select(m => (JsonNode)m).ToArray()),
        };
    }
}
