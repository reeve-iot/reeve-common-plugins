using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.Sonos.Tests;

public sealed class SonosPluginTests
{
    private const string LivingRoom = "RINCON_A";
    private const string Kitchen = "RINCON_B";

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private static FakeHousehold TwoRooms()
    {
        var household = new FakeHousehold();
        var living = household.Add(LivingRoom, "Living Room", "Sonos Arc");
        living.TransportState = "PLAYING";
        living.TrackUri = "x-sonos-http:track.mp3";
        living.Title = "So What";
        household.Add(Kitchen, "Kitchen");
        return household;
    }

    private static Dictionary<string, string> StaticConfig(FakeHousehold household) => new()
    {
        ["DiscoveryMode"] = "StaticOnly",
        ["StaticSpeakers"] = $"127.0.0.1:{household.Rooms[0].Port}",
    };

    private static SonosPlugin NewPlugin(
        FakeHousehold household, FakePluginHostServices host, Dictionary<string, string>? config = null) =>
        new(Guid.NewGuid(), config ?? StaticConfig(household), host.With<IHttpEgress>(household))
        {
            LeaseRetryInterval = TimeSpan.FromMilliseconds(20),
        };

    private static bool Published(FakePluginHostServices host, string uid) =>
        host.DeviceEventSink.CanonicalStateChanges.Any(c => c.DeviceSourceId == uid);

    private static DeviceCommand Play() =>
        DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));

    [Fact]
    public void The_factory_requests_what_the_manifest_declares()
    {
        var factory = new SonosPluginFactory();

        factory.PluginTypeId.Should().Be("sonos");
        factory.RequestedPermissions.Should().Equal(PluginPermissions.HttpOutbound);
        factory.RequestedHosts.Should().Equal("*");
    }

    [Fact]
    public async Task One_static_speaker_brings_in_every_room_of_its_household()
    {
        var household = TwoRooms();
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(household, host);

        await plugin.StartAsync(default);
        await WaitUntilAsync(() => Published(host, LivingRoom) && Published(host, Kitchen));

        host.DeviceEventSink.Discovered.OfType<DiscoveredMediaPlayerDevice>().Select(d => (d.SourceId, d.FriendlyName))
            .Should().BeEquivalentTo([(LivingRoom, "Living Room"), (Kitchen, "Kitchen")]);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_bonded_invisible_speaker_is_not_a_device()
    {
        var household = TwoRooms();
        var sub = household.Add("RINCON_SUB", "Living Room", "Sonos Sub");
        sub.Invisible = true;
        household.Group(household.Rooms[0], sub);
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(household, host);

        await plugin.StartAsync(default);
        await WaitUntilAsync(() => Published(host, LivingRoom) && Published(host, Kitchen));
        await plugin.TriggerResyncAsync(default);

        host.DeviceEventSink.Discovered.Select(d => d.SourceId).Should().BeEquivalentTo(LivingRoom, Kitchen);
    }

    [Fact]
    public async Task Speakers_found_by_the_search_are_connected_with_their_household()
    {
        var household = TwoRooms();
        using var host = new FakePluginHostServices();
        var searches = 0;
        await using var plugin = new SonosPlugin(Guid.NewGuid(), new Dictionary<string, string>(), host.With<IHttpEgress>(household))
        {
            SsdpSearch = _ =>
            {
                searches++;
                return Task.FromResult<IReadOnlyList<Uri>>([new Uri(household.Rooms[1].BaseUrl, "/xml/device_description.xml")]);
            },
        };

        await plugin.StartAsync(default);
        await WaitUntilAsync(() => Published(host, LivingRoom) && Published(host, Kitchen));

        searches.Should().Be(1);
    }

    [Fact]
    public async Task A_failing_search_does_not_keep_the_static_speakers_from_being_found()
    {
        var household = TwoRooms();
        using var host = new FakePluginHostServices();
        var config = StaticConfig(household);
        config["DiscoveryMode"] = "Both";
        await using var plugin = new SonosPlugin(Guid.NewGuid(), config, host.With<IHttpEgress>(household))
        {
            SsdpSearch = _ => throw new System.Net.Sockets.SocketException(),
        };

        await plugin.StartAsync(default);

        await WaitUntilAsync(() => Published(host, LivingRoom) && Published(host, Kitchen));
    }

    [Fact]
    public async Task A_static_only_instance_never_searches_the_network()
    {
        var household = TwoRooms();
        using var host = new FakePluginHostServices();
        var searched = false;
        await using var plugin = new SonosPlugin(Guid.NewGuid(), StaticConfig(household), host.With<IHttpEgress>(household))
        {
            SsdpSearch = _ => { searched = true; return Task.FromResult<IReadOnlyList<Uri>>([]); },
        };

        await plugin.StartAsync(default);
        await WaitUntilAsync(() => Published(host, LivingRoom));

        searched.Should().BeFalse();
    }

    [Fact]
    public async Task A_resync_reads_every_speaker_again()
    {
        var household = TwoRooms();
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(household, host);
        await plugin.StartAsync(default);
        await WaitUntilAsync(() => Published(host, LivingRoom) && Published(host, Kitchen));

        household.Rooms[1].Volume = 61;
        await plugin.TriggerResyncAsync(default);

        ((MediaPlayerDevice)host.DeviceEventSink.CanonicalStateChanges.Last(c => c.DeviceSourceId == Kitchen).State)
            .Volume.Should().Be(61);
    }

    [Fact]
    public async Task A_typed_command_reaches_the_speaker()
    {
        var household = TwoRooms();
        household.Rooms[0].TransportState = "PAUSED_PLAYBACK";
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(household, host);
        await plugin.StartAsync(default);
        await WaitUntilAsync(() => Published(host, LivingRoom));

        await plugin.SendDeviceCommandAsync(LivingRoom, Play(), default);

        household.Commands.Should().ContainSingle().Which.Should().Match<ReceivedAction>(a => a.Uid == LivingRoom && a.Action == "Play");
    }

    [Fact]
    public async Task A_command_for_an_unknown_speaker_fails_and_says_why()
    {
        var household = TwoRooms();
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(household, host);
        await plugin.StartAsync(default);

        var send = () => plugin.SendDeviceCommandAsync("RINCON_NOWHERE", Play(), default);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("not connected");
    }

    [Fact]
    public async Task The_raw_command_path_is_refused()
    {
        var household = TwoRooms();
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(household, host);

        var send = () => plugin.SendDeviceCommandAsync(LivingRoom, "set", "{}", default);

        await send.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task Without_the_http_grant_the_instance_is_not_configured_and_does_not_throw()
    {
        using var host = new FakePluginHostServices();
        await using var plugin = new SonosPlugin(Guid.NewGuid(), new Dictionary<string, string>(), host);

        await plugin.StartAsync(default);

        plugin.GetHealth().Should().Match<PluginHealthReport>(h =>
            h.Status == PluginHealthStatus.NotConfigured && h.Message!.Contains("http.outbound"));
    }

    [Theory]
    [InlineData("DiscoveryMode", "Sometimes", "Discovery mode")]
    [InlineData("StaticSpeakers", "192.0.2.50, 010.0.0.1", "static speaker")]
    public async Task A_wrong_setting_is_reported_as_not_configured_without_repeating_the_value(string key, string value, string names)
    {
        var household = TwoRooms();
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(household, host, new Dictionary<string, string> { [key] = value });

        await plugin.StartAsync(default);

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain(names).And.NotContain(value.Split(',').Last().Trim());
        household.Received.Should().BeEmpty("a misconfigured instance reaches no speaker");
    }

    [Fact]
    public async Task Only_the_replica_that_holds_a_speaker_polls_it_and_a_follower_forwards_commands_to_it()
    {
        var household = TwoRooms();
        household.Rooms[0].TransportState = "PAUSED_PLAYBACK";
        var shared = new SharedOwnership();
        using var holderHost = new FakePluginHostServices();
        using var followerHost = new FakePluginHostServices();
        var holderReplica = shared.ForReplica();
        var followerReplica = shared.ForReplica();
        await using var holder = NewPlugin(household, holderHost.With<IPluginConnectionOwnership>(holderReplica));
        holderReplica.Plugin = holder;
        await holder.StartAsync(default);
        await WaitUntilAsync(() => Published(holderHost, LivingRoom) && Published(holderHost, Kitchen));

        await using var follower = NewPlugin(household, followerHost.With<IPluginConnectionOwnership>(followerReplica));
        followerReplica.Plugin = follower;
        await follower.StartAsync(default);
        await WaitUntilAsync(() => followerReplica.AcquireAttempts >= 2);

        await follower.SendDeviceCommandAsync(LivingRoom, Play(), default);

        household.Commands.Should().ContainSingle().Which.Action.Should().Be("Play");
        shared.HolderCalls.Should().Be(1);
        followerHost.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty("a follower publishes nothing");
        follower.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy, "a replica that holds no speaker is not degraded");
    }

    [Fact]
    public async Task A_follower_takes_a_speaker_over_when_the_holder_stops()
    {
        var household = TwoRooms();
        var shared = new SharedOwnership();
        using var holderHost = new FakePluginHostServices();
        using var followerHost = new FakePluginHostServices();
        var holder = NewPlugin(household, holderHost.With<IPluginConnectionOwnership>(shared.ForReplica()));
        await holder.StartAsync(default);
        await WaitUntilAsync(() => Published(holderHost, LivingRoom) && Published(holderHost, Kitchen));
        await using var follower = NewPlugin(household, followerHost.With<IPluginConnectionOwnership>(shared.ForReplica()));
        await follower.StartAsync(default);

        await holder.DisposeAsync();

        await WaitUntilAsync(() => Published(followerHost, LivingRoom) && Published(followerHost, Kitchen));
    }

    [Fact]
    public async Task Diagnostics_list_the_speakers_and_their_state()
    {
        var household = TwoRooms();
        using var host = new FakePluginHostServices();
        await using var plugin = NewPlugin(household, host);
        await plugin.StartAsync(default);
        await WaitUntilAsync(() => Published(host, LivingRoom) && Published(host, Kitchen));

        var data = await plugin.CollectAsync(default);

        data["onlineSpeakerCount"].Should().Be(2);
        var speakers = (Dictionary<string, Dictionary<string, object?>>)data["speakers"]!;
        speakers[LivingRoom].Should().Contain("room", "Living Room").And.Contain("model", "Sonos Arc").And.Contain("state", "playing");
    }
}
