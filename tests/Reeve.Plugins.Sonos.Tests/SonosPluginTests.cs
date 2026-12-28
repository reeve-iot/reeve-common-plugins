using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Xunit;

namespace Reeve.Plugins.Sonos.Tests;

public sealed class SonosPluginTests
{
    private const string LivingRoom = "RINCON_A";
    private const string Kitchen = "RINCON_B";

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
        ["StaticSpeakers"] = household.Rooms[0].Host,
    };

    private static SonosPlugin NewPlugin(
        FakeHousehold household, SignallingHost host, Dictionary<string, string>? config = null) =>
        new(Guid.NewGuid(), config ?? StaticConfig(household), host.With<IHttpEgress>(household))
        {
            LeaseRetryInterval = TimeSpan.FromMilliseconds(20),
        };

    private static DeviceCommand Play() =>
        DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));

    [Fact]
    public async Task One_static_speaker_brings_in_every_room_of_its_household()
    {
        var household = TwoRooms();
        using var host = new SignallingHost();
        await using var plugin = NewPlugin(household, host);

        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);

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
        using var host = new SignallingHost();
        await using var plugin = NewPlugin(household, host);

        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);
        await plugin.TriggerResyncAsync(default);

        host.DeviceEventSink.Discovered.Select(d => d.SourceId).Should().BeEquivalentTo(LivingRoom, Kitchen);
    }

    [Fact]
    public async Task Speakers_found_by_the_search_are_connected_with_their_household()
    {
        var household = TwoRooms();
        using var host = new SignallingHost();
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
        await host.WhenPublishedAsync(LivingRoom, Kitchen);

        searches.Should().Be(1);
    }

    [Fact]
    public async Task A_failing_search_does_not_keep_the_static_speakers_from_being_found()
    {
        var household = TwoRooms();
        using var host = new SignallingHost();
        var config = StaticConfig(household);
        config["DiscoveryMode"] = "Both";
        await using var plugin = new SonosPlugin(Guid.NewGuid(), config, host.With<IHttpEgress>(household))
        {
            SsdpSearch = _ => throw new System.Net.Sockets.SocketException(),
        };

        await plugin.StartAsync(default);

        await host.WhenPublishedAsync(LivingRoom, Kitchen);
    }

    [Fact]
    public async Task A_static_only_instance_never_searches_the_network()
    {
        var household = TwoRooms();
        using var host = new SignallingHost();
        var searched = false;
        await using var plugin = new SonosPlugin(Guid.NewGuid(), StaticConfig(household), host.With<IHttpEgress>(household))
        {
            SsdpSearch = _ => { searched = true; return Task.FromResult<IReadOnlyList<Uri>>([]); },
        };

        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom);

        searched.Should().BeFalse();
    }

    [Fact]
    public async Task A_resync_reads_every_speaker_again()
    {
        var household = TwoRooms();
        using var host = new SignallingHost();
        await using var plugin = NewPlugin(household, host);
        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);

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
        using var host = new SignallingHost();
        await using var plugin = NewPlugin(household, host);
        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom);

        await plugin.SendDeviceCommandAsync(LivingRoom, Play(), default);

        household.Commands.Should().ContainSingle().Which.Should().Match<ReceivedAction>(a => a.Uid == LivingRoom && a.Action == "Play");
    }

    [Fact]
    public async Task A_command_for_an_unknown_speaker_fails_and_says_why()
    {
        var household = TwoRooms();
        using var host = new SignallingHost();
        await using var plugin = NewPlugin(household, host);
        await plugin.StartAsync(default);

        var send = () => plugin.SendDeviceCommandAsync("RINCON_NOWHERE", Play(), default);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("not connected");
    }

    [Fact]
    public async Task The_raw_command_path_is_refused()
    {
        var household = TwoRooms();
        using var host = new SignallingHost();
        await using var plugin = NewPlugin(household, host);

        var send = () => plugin.SendDeviceCommandAsync(LivingRoom, "set", "{}", default);

        await send.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task Without_the_http_grant_the_instance_is_not_configured_and_does_not_throw()
    {
        using var host = new SignallingHost();
        await using var plugin = new SonosPlugin(Guid.NewGuid(), new Dictionary<string, string>(), host);

        await plugin.StartAsync(default);

        plugin.GetHealth().Should().Match<PluginHealthReport>(h =>
            h.Status == PluginHealthStatus.NotConfigured && h.Message!.Contains("http.outbound"));
    }

    [Theory]
    [InlineData("DiscoveryMode", "Sometimes", "Discovery mode")]
    [InlineData("StaticSpeakers", "192.0.2.50, 010.0.0.1", "static speaker at position 2")]
    [InlineData("StaticSpeakers", "239.255.255.250", "a multicast address")]
    public async Task A_wrong_setting_is_reported_as_not_configured_without_repeating_the_value(string key, string value, string names)
    {
        var household = TwoRooms();
        using var host = new SignallingHost();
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
        using var holderHost = new SignallingHost();
        using var followerHost = new SignallingHost();
        var holderReplica = shared.ForReplica();
        var followerReplica = shared.ForReplica();
        await using var holder = NewPlugin(household, holderHost.With<IPluginConnectionOwnership>(holderReplica));
        holderReplica.Plugin = holder;
        await holder.StartAsync(default);
        await holderHost.WhenPublishedAsync(LivingRoom, Kitchen);

        await using var follower = NewPlugin(household, followerHost.With<IPluginConnectionOwnership>(followerReplica));
        followerReplica.Plugin = follower;
        await follower.StartAsync(default);
        await followerReplica.WhenAttemptedAsync(2);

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
        using var holderHost = new SignallingHost();
        using var followerHost = new SignallingHost();
        var holder = NewPlugin(household, holderHost.With<IPluginConnectionOwnership>(shared.ForReplica()));
        await holder.StartAsync(default);
        await holderHost.WhenPublishedAsync(LivingRoom, Kitchen);
        await using var follower = NewPlugin(household, followerHost.With<IPluginConnectionOwnership>(shared.ForReplica()));
        await follower.StartAsync(default);

        await holder.DisposeAsync();

        await followerHost.WhenPublishedAsync(LivingRoom, Kitchen);
    }

    [Fact]
    public async Task Diagnostics_list_the_speakers_and_their_state()
    {
        var household = TwoRooms();
        using var host = new SignallingHost();
        await using var plugin = NewPlugin(household, host);
        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);

        var data = await plugin.CollectAsync(default);

        data["onlineSpeakerCount"].Should().Be(2);
        var speakers = (Dictionary<string, Dictionary<string, object?>>)data["speakers"]!;
        speakers[LivingRoom].Should().Contain("room", "Living Room").And.Contain("model", "Sonos Arc").And.Contain("state", "playing");
    }

    [Fact]
    public async Task A_speaker_whose_lease_moves_to_a_peer_is_let_go_without_being_reported_offline_and_taken_back_when_free()
    {
        var household = TwoRooms();
        var shared = new SharedOwnership();
        var replica = shared.ForReplica();
        var clock = new ManualTimeProvider();
        var fenceInterval = TimeSpan.FromSeconds(7);
        using var host = new SignallingHost();
        await using var plugin = new SonosPlugin(
            Guid.NewGuid(), StaticConfig(household), host.With<IHttpEgress>(household).With<IPluginConnectionOwnership>(replica))
        {
            Clock = clock, LeaseRetryInterval = TimeSpan.FromMilliseconds(20), OwnershipFenceInterval = fenceInterval,
        };
        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + fenceInterval, count: 2);
        var attempts = replica.AcquireAttempts;

        shared.MoveToPeer(Kitchen);
        clock.Advance(fenceInterval);
        await replica.WhenAttemptedAsync(attempts + 1);

        (await plugin.CollectAsync(default))["polledSpeakerCount"].Should().Be(1);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        host.DeviceEventSink.AvailabilityChanges.Should().OnlyContain(a => a.Online, "losing the lease is not an outage");

        var publishedBefore = host.DeviceEventSink.CanonicalStateChanges.Count(c => c.DeviceSourceId == Kitchen);
        shared.Free(Kitchen);
        await host.WhenAsync(sink => sink.CanonicalStateChanges.Count(c => c.DeviceSourceId == Kitchen) > publishedBefore);
    }

    [Fact]
    public async Task A_stop_lets_every_speaker_go_even_when_releasing_a_lease_fails()
    {
        var household = TwoRooms();
        var replica = new SharedOwnership().ForReplica();
        replica.ReleaseFailure = new TimeoutException("the lease store does not answer");
        using var host = new SignallingHost();
        var plugin = NewPlugin(household, host.With<IPluginConnectionOwnership>(replica));
        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);

        var stop = () => plugin.StopAsync(default);

        await stop.Should().NotThrowAsync();
        replica.ReleaseAttempts.Should().Be(2);
        household.Clients.Should().OnlyContain(c => c.Disposed, "an open client keeps the load context alive");
    }

    [Fact]
    public async Task A_group_member_described_before_its_coordinator_still_offers_the_coordinators_inputs()
    {
        const string Office = "RINCON_C";
        var household = TwoRooms();
        var (living, kitchen) = (household.Rooms[0], household.Rooms[1]);
        household.Add(Office, "Office");
        household.Group(living, kitchen);
        household.ListCoordinatorLast = true;
        var livingDescribed = household.Held[LivingRoom] = new TaskCompletionSource();
        using var host = new SignallingHost();
        var config = StaticConfig(household);
        config["StaticSpeakers"] = kitchen.Host;
        await using var plugin = NewPlugin(household, host, config);

        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(Office);
        livingDescribed.SetResult();
        await host.WhenPublishedAsync(Kitchen, LivingRoom);

        host.DeviceEventSink.Discovered.OfType<DiscoveredMediaPlayerDevice>().Single(d => d.SourceId == Kitchen)
            .Source!.AllowedValues.Should().Equal("TV");
    }

    [Theory]
    [InlineData("0", 1)]
    [InlineData("-5", 1)]
    [InlineData("100000", 3600)]
    [InlineData("often", 10)]
    public async Task A_poll_interval_out_of_range_is_moved_into_it_with_a_warning(string configured, int seconds)
    {
        var household = TwoRooms();
        var clock = new ManualTimeProvider();
        var log = new WarningLog();
        using var host = new SignallingHost(log);
        var config = StaticConfig(household);
        config["PollIntervalSeconds"] = configured;
        config["ScanIntervalMinutes"] = "1440";
        await using var plugin = new SonosPlugin(Guid.NewGuid(), config, host.With<IHttpEgress>(household)) { Clock = clock };

        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);

        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromSeconds(seconds));
        log.Warnings.Should().ContainSingle().Which.Should().Contain("PollIntervalSeconds").And.Contain($"using {seconds}");
    }

    [Fact]
    public async Task Intervals_within_range_or_left_empty_raise_no_warning()
    {
        var household = TwoRooms();
        var log = new WarningLog();
        using var host = new SignallingHost(log);
        var config = StaticConfig(household);
        config["PollIntervalSeconds"] = "30";
        config["ScanIntervalMinutes"] = "";
        await using var plugin = NewPlugin(household, host, config);

        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);

        log.Warnings.Should().BeEmpty();
    }

    private static DeviceCommand Volume(double percent) =>
        DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", percent));

    [Fact]
    public async Task After_two_speakers_swap_addresses_a_command_is_refused_until_it_reaches_the_right_one()
    {
        var household = TwoRooms();
        var (living, kitchen) = (household.Rooms[0], household.Rooms[1]);
        using var host = new SignallingHost();
        await using var plugin = new SonosPlugin(Guid.NewGuid(), StaticConfig(household), host.With<IHttpEgress>(household))
        {
            Clock = new ManualTimeProvider(),
        };
        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);
        var published = host.DeviceEventSink.CanonicalStateChanges.Count(c => c.DeviceSourceId == Kitchen);

        (living.Host, kitchen.Host) = (kitchen.Host, living.Host);
        var send = () => plugin.SendDeviceCommandAsync(Kitchen, Volume(90), default);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("not sent").And.Contain("another device answers");
        household.Commands.Should().BeEmpty();

        await host.WhenAsync(sink => sink.CanonicalStateChanges.Count(c => c.DeviceSourceId == Kitchen) > published);
        await plugin.SendDeviceCommandAsync(Kitchen, Volume(90), default);
        kitchen.Volume.Should().Be(90);
        living.Volume.Should().Be(20);
    }

    [Fact]
    public async Task A_member_reported_at_an_address_no_speaker_has_is_never_contacted()
    {
        var household = TwoRooms();
        household.Rooms[1].ReportedLocation = "http://169.254.169.254:1400/xml/device_description.xml";
        using var host = new SignallingHost();
        var clock = new ManualTimeProvider();
        await using var plugin = new SonosPlugin(
            Guid.NewGuid(), StaticConfig(household), host.With<IHttpEgress>(household)) { Clock = clock };

        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromMinutes(5));

        household.Requested.Should().OnlyContain(uri => uri.Host == household.Rooms[0].Host);
    }

    [Fact]
    public async Task A_static_speaker_that_cannot_be_reached_makes_the_instance_degraded_and_is_named()
    {
        var household = TwoRooms();
        household.Rooms[0].Unreachable = true;
        using var host = new SignallingHost();
        var clock = new ManualTimeProvider();
        await using var plugin = new SonosPlugin(
            Guid.NewGuid(), StaticConfig(household), host.With<IHttpEgress>(household)) { Clock = clock };

        await plugin.StartAsync(default);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromMinutes(5));

        plugin.GetHealth().Should().Match<PluginHealthReport>(h => h.Status == PluginHealthStatus.Degraded
            && h.Message!.Contains(household.Rooms[0].Host) && h.Message.Contains("cannot be reached"));
    }

    [Fact]
    public async Task Health_names_the_speaker_that_is_offline_and_why()
    {
        var household = TwoRooms();
        using var host = new SignallingHost();
        await using var plugin = NewPlugin(household, host);
        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);

        household.Rooms[1].Unreachable = true;
        await plugin.TriggerResyncAsync(default);

        plugin.GetHealth().Should().Match<PluginHealthReport>(h => h.Status == PluginHealthStatus.Degraded
            && h.Message == "1/2 speakers online. Kitchen: it cannot be reached");
    }

    [Fact]
    public async Task A_member_that_never_answers_does_not_hold_up_the_others()
    {
        var household = TwoRooms();
        household.Add("RINCON_C", "Office");
        household.Held["RINCON_C"] = new TaskCompletionSource();
        using var host = new SignallingHost();
        await using var plugin = new SonosPlugin(Guid.NewGuid(), StaticConfig(household), host.With<IHttpEgress>(household))
        {
            Clock = new ManualTimeProvider(),
        };

        await plugin.StartAsync(default);

        await host.WhenPublishedAsync(LivingRoom, Kitchen);
    }

    [Fact]
    public async Task Speakers_beyond_the_limit_are_ignored_with_one_warning()
    {
        var household = new FakeHousehold();
        for (var i = 0; i < SonosPlugin.MaxSpeakers + 3; i++) household.Add($"RINCON_{i}", $"Room {i}");
        var log = new WarningLog();
        using var host = new SignallingHost(log);
        await using var plugin = NewPlugin(household, host);

        var admitted = household.Rooms.Select(r => plugin.Admit(r.Description)).ToList();

        admitted.Count(a => a).Should().Be(SonosPlugin.MaxSpeakers);
        plugin.Admit(household.Rooms[0].Description).Should().BeTrue("a known speaker stays known");
        log.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task Disposing_twice_or_stopping_afterwards_does_nothing()
    {
        var household = TwoRooms();
        using var host = new SignallingHost();
        var plugin = NewPlugin(household, host);
        await plugin.StartAsync(default);
        await plugin.DisposeAsync();

        var again = async () => { await plugin.DisposeAsync(); await plugin.StopAsync(default); };

        await again.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_command_cut_off_by_a_stop_says_that_it_may_have_run()
    {
        var household = TwoRooms();
        household.Held["Play"] = new TaskCompletionSource();
        using var host = new SignallingHost();
        var plugin = NewPlugin(household, host);
        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);
        var send = plugin.SendDeviceCommandAsync(LivingRoom, Play(), default);
        await household.WhenReceivedAsync("Play");

        await plugin.DisposeAsync();

        var failure = () => send;
        (await failure.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain("plugin stopped").And.Contain("may still carry it out");
    }

    [Fact]
    public async Task A_moved_speaker_that_is_not_reachable_yet_is_looked_for_again_soon()
    {
        var household = TwoRooms();
        var (living, kitchen) = (household.Rooms[0], household.Rooms[1]);
        using var host = new SignallingHost();
        var clock = new ManualTimeProvider();
        var config = StaticConfig(household);
        config["ScanIntervalMinutes"] = "1440";
        config["PollIntervalSeconds"] = "3600";
        await using var plugin = new SonosPlugin(Guid.NewGuid(), config, host.With<IHttpEgress>(household)) { Clock = clock };
        await plugin.StartAsync(default);
        await host.WhenPublishedAsync(LivingRoom, Kitchen);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromDays(1));
        var published = host.DeviceEventSink.CanonicalStateChanges.Count(c => c.DeviceSourceId == Kitchen);

        var stranger = household.Add("RINCON_NEW", "Hall");
        (stranger.Host, kitchen.Host) = (kitchen.Host, "192.0.2.99");
        kitchen.Unreachable = true;
        await plugin.TriggerResyncAsync(default);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + SonosPlugin.FirstMoveRetry);
        kitchen.Unreachable = false;
        clock.Advance(SonosPlugin.FirstMoveRetry);

        await host.WhenAsync(sink => sink.CanonicalStateChanges.Count(c => c.DeviceSourceId == Kitchen) > published);
    }
}
