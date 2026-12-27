using AppleTvControlLibrary.Protocol;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.AppleTv.Links;
using Reeve.Plugins.AppleTv.Support;
using Xunit;

namespace Reeve.Plugins.AppleTv.Tests;

public sealed class AppleTvPluginTests
{
    private const string DeviceId = "tv-1";
    private const string Credentials = "aa:bb:cc:dd";

    private static Dictionary<string, string> Config() => new()
    {
        ["host"] = "192.0.2.20",
        ["deviceId"] = DeviceId,
        ["name"] = "Living room",
        ["companionCredentials"] = Credentials,
        ["airPlayCredentials"] = Credentials,
    };

    private static AppleTvPlugin Plugin(ObservedHost host, IAppleTvConnector connector, Dictionary<string, string>? config = null) =>
        new(Guid.NewGuid(), config ?? Config(), host)
        {
            Connector = connector,
            ProbeInterval = TimeSpan.FromMilliseconds(20),
            LeaseRetryInterval = TimeSpan.FromMilliseconds(10),
            ReconnectDelay = TimeSpan.FromMilliseconds(1),
            FirstReconnectDelay = TimeSpan.FromMilliseconds(5),
            LongestReconnectDelay = TimeSpan.FromMilliseconds(20),
        };

    private static async Task<AppleTvPlugin> StartedAsync(ObservedHost host, FakeCompanion companion, INowPlayingLink? nowPlaying)
    {
        var plugin = Plugin(host, new FakeConnector(() => new AppleTvSession(companion, nowPlaying)));
        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(_ => true, "a first state");
        return plugin;
    }

    [Theory]
    [InlineData("host", "", "address")]
    [InlineData("host", "two words", "address")]
    [InlineData("host", "192.0.2.020", "ambiguous")]
    [InlineData("host", "2001:db8::1", "IPv4")]
    [InlineData("host", "224.0.0.251", "multicast")]
    [InlineData("host", "255.255.255.255", "broadcast")]
    [InlineData("host", "0.0.0.0", "unspecified")]
    [InlineData("host", "127.0.0.1", "loopback")]
    [InlineData("host", "localhost", "loopback")]
    [InlineData("host", "LOCALHOST.", "loopback")]
    [InlineData("host", "127.0.0.1.", "ambiguous")]
    [InlineData("companionPort", "70000", "Companion port")]
    [InlineData("airPlayPort", "x", "AirPlay port")]
    [InlineData("deviceId", "", "identifier")]
    [InlineData("companionCredentials", "", "Companion pairing")]
    [InlineData("companionCredentials", "zz:bb:cc:dd", "Companion pairing")]
    [InlineData("airPlayCredentials", "secret", "AirPlay pairing")]
    public async Task A_wrong_setting_is_reported_as_not_configured_without_its_value(string key, string value, string named)
    {
        var config = Config();
        config[key] = value;
        using var host = new ObservedHost();
        var connector = new FakeConnector(() => throw new AppleTvUnreachableException("unused"));
        await using var plugin = Plugin(host, connector, config);

        await plugin.StartAsync(CancellationToken.None);

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain(named);
        if (key.EndsWith("Credentials", StringComparison.Ordinal) && value.Length > 0) health.Message.Should().NotContain(value);
        connector.Attempts.Should().Be(0);
    }

    [Fact]
    public async Task A_refused_command_sends_nothing_of_itself()
    {
        using var host = new ObservedHost();
        var companion = new FakeCompanion();
        await using var plugin = await StartedAsync(host, companion, new FakeNowPlaying());

        var act = () => plugin.SendDeviceCommandAsync(DeviceId, Commands.Of(
            DeviceCommandValue.Toggle(AppleTvDeviceModel.IsOnKey, true),
            DeviceCommandValue.OpenEnum(AppleTvDeviceModel.SourceKey, "Unknown app")), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Unknown app*");
        companion.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Switching_off_an_Apple_TV_that_sleeps_presses_nothing()
    {
        using var host = new ObservedHost();
        var companion = new FakeCompanion { Status = SystemStatus.Asleep };
        await using var plugin = await StartedAsync(host, companion, null);

        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Power(false), CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Power(true), CancellationToken.None);

        companion.Sent.Should().Equal("release Wake");
    }

    [Fact]
    public async Task Volume_is_refused_while_no_output_can_set_it_and_stays_declared_once_seen()
    {
        using var host = new ObservedHost();
        var companion = new FakeCompanion { Volume = 20 };
        await using var plugin = await StartedAsync(host, companion, null);
        companion.Volume = null;
        companion.RaiseChanged();
        await host.StateAsync(s => s.Volume is null, "no volume");

        var act = () => plugin.SendDeviceCommandAsync(DeviceId, Commands.Volume(30), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot set a volume now*");
        host.Recorded.CapabilityChanges.Should().ContainSingle()
            .Which.Descriptor.Capabilities.Should().Contain(c => c.Key == AppleTvDeviceModel.VolumeKey);
    }

    [Fact]
    public async Task An_unanswered_command_is_a_timeout_that_says_it_may_have_run()
    {
        using var host = new ObservedHost();
        var companion = new FakeCompanion { Failure = new ProtocolException("No response received") };
        await using var plugin = await StartedAsync(host, companion, null);

        var act = () => plugin.SendDeviceCommandAsync(DeviceId, "sendKey", """{"sendKey":{"key":"menu"} }""", CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*may have been carried out*No response received*");
    }

    [Theory]
    [InlineData("play", "Play", "media Play")]
    [InlineData("pause", "Pause", "media Pause")]
    [InlineData("next", "NextTrack", "media NextTrack")]
    [InlineData("previous", "PreviousTrack", "media PreviousTrack")]
    public async Task Playback_takes_AirPlay_when_it_is_paired_and_Companion_when_not(string token, string airPlay, string viaCompanion)
    {
        using var pairedHost = new ObservedHost();
        using var companionHost = new ObservedHost();
        var nowPlaying = new FakeNowPlaying();
        var companion = new FakeCompanion();
        await using var paired = await StartedAsync(pairedHost, new FakeCompanion(), nowPlaying);
        await using var companionOnly = await StartedAsync(companionHost, companion, null);

        await paired.SendDeviceCommandAsync(DeviceId, Commands.Transport(token), CancellationToken.None);
        await companionOnly.SendDeviceCommandAsync(DeviceId, Commands.Transport(token), CancellationToken.None);

        nowPlaying.Sent.Should().Equal(airPlay);
        companion.Sent.Should().Equal(viaCompanion);
    }

    [Fact]
    public async Task Now_playing_commands_and_an_absolute_volume_travel_over_AirPlay()
    {
        using var host = new ObservedHost();
        var nowPlaying = new FakeNowPlaying { Current = new NowPlaying(PlaybackPhase.Playing) { Volume = 40 } };
        var companion = new FakeCompanion { Volume = 10, KeyboardFocused = true };
        await using var plugin = await StartedAsync(host, companion, nowPlaying);

        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Position(-5), CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, Commands.Volume(150), CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "setShuffle", """{"setShuffle":{"shuffle":false} }""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "setRepeat", """{"setRepeat":{"repeat":"all"} }""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "skip", """{"skip":{"direction":"forward"} }""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "appendText", """{"appendText":{"text":"film"} }""", CancellationToken.None);

        nowPlaying.Sent.Should().Equal("seek 0", "volume 100", "shuffle False", "repeat all", "forward");
        companion.Sent.Should().Equal("text film");
        host.State!.Volume.Should().Be(40);
    }

    [Fact]
    public async Task A_command_without_a_known_value_is_refused_and_the_diagnostics_show_the_links()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host, new FakeCompanion(), new FakeNowPlaying());

        var act = () => plugin.SendDeviceCommandAsync(DeviceId, Commands.Of(), CancellationToken.None);
        var diagnostics = await plugin.CollectAsync(CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no value*");
        diagnostics.Should().Contain("connected", true).And.Contain("appCount", 1).And.Contain("nowPlayingPaired", true);
        diagnostics.Values.Should().NotContain(Credentials);
    }

    [Fact]
    public async Task A_refused_pairing_is_a_problem_until_a_connection_succeeds()
    {
        using var host = new ObservedHost();
        var accepts = false;
        await using var plugin = Plugin(host, new FakeConnector(() => Volatile.Read(ref accepts)
            ? new AppleTvSession(new FakeCompanion(), null)
            : throw new AppleTvPairingRefusedException("Companion", new InvalidOperationException())));
        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(false);
        await UntilHealthAsync(plugin, PluginHealthStatus.Unhealthy);

        Volatile.Write(ref accepts, true);
        await host.OnlineAsync(true);

        host.Issues.OpenIssues.Should().BeEmpty();
        host.Issues.ClearedIssues.Should().Contain(issue => issue.Code == AppleTvPlugin.PairingRefusedIssue);
    }

    [Fact]
    public async Task A_disposed_plugin_refuses_commands_and_can_be_disposed_again()
    {
        using var host = new ObservedHost();
        var plugin = await StartedAsync(host, new FakeCompanion(), null);
        await plugin.DisposeAsync();
        await plugin.DisposeAsync();

        var act = () => plugin.SendDeviceCommandAsync(DeviceId, Commands.Power(true), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not running*");
    }

    private static async Task UntilHealthAsync(AppleTvPlugin plugin, PluginHealthStatus status)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (plugin.GetHealth().Status != status)
        {
            patience.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    [Fact]
    public async Task Text_and_playback_modes_can_be_written_as_plain_values()
    {
        using var host = new ObservedHost();
        var nowPlaying = new FakeNowPlaying { Current = new NowPlaying(PlaybackPhase.Playing) };
        var companion = new FakeCompanion { KeyboardFocused = true };
        await using var plugin = await StartedAsync(host, companion, nowPlaying);

        await plugin.SendDeviceCommandAsync(DeviceId, "setShuffle", """{"setShuffle":true}""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "setRepeat", """{"setRepeat":"track"}""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(DeviceId, "setText", """{"setText":"film"}""", CancellationToken.None);

        nowPlaying.Sent.Should().Equal("shuffle True", "repeat track");
        companion.Sent.Should().Equal("text film");
    }

    [Theory]
    [InlineData("\"on\"", "shuffle True")]
    [InlineData("\"off\"", "shuffle False")]
    [InlineData("{\"shuffle\":\"off\"}", "shuffle False")]
    [InlineData("false", "shuffle False")]
    [InlineData("{\"shuffle\":true}", "shuffle True")]
    public async Task Shuffle_is_switched_by_on_and_off_or_a_boolean(string value, string sent)
    {
        using var host = new ObservedHost();
        var nowPlaying = new FakeNowPlaying { Current = new NowPlaying(PlaybackPhase.Playing) };
        await using var plugin = await StartedAsync(host, new FakeCompanion(), nowPlaying);

        await plugin.SendDeviceCommandAsync(
            DeviceId, "setShuffle", "{\"setShuffle\":" + value + "}", CancellationToken.None);

        nowPlaying.Sent.Should().Equal(sent);
    }

    [Fact]
    public async Task Several_raw_properties_in_one_request_are_refused_with_what_to_do()
    {
        using var host = new ObservedHost();
        var companion = new FakeCompanion();
        await using var plugin = await StartedAsync(host, companion, null);

        var act = () => plugin.SendDeviceCommandAsync(
            DeviceId, "composite", """{"sendKey":"home","skip":"forward"}""", CancellationToken.None);

        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*one raw property at a time*");
        companion.Sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("sendKey", """{"sendKey":{"key":"menu","hold":true} }""", "hold Menu")]
    [InlineData("sendKey", """{"sendKey":"home"}""", "press Home")]
    [InlineData("launch", """{"launch":{"app":"https://tv.apple.com/show/x"} }""", "launch https://tv.apple.com/show/x")]
    [InlineData("launch", """{"launch":"com.apple.TVMusic"}""", "launch com.apple.TVMusic")]
    [InlineData("skip", """{"skip":{"direction":"backward"} }""", "skip -10")]
    [InlineData("skip", """{"skip":"forward"}""", "skip 10")]
    public async Task Raw_commands_reach_the_Companion_link(string name, string payload, string sent)
    {
        using var host = new ObservedHost();
        var companion = new FakeCompanion();
        await using var plugin = await StartedAsync(host, companion, null);

        await plugin.SendDeviceCommandAsync(DeviceId, name, payload, CancellationToken.None);

        companion.Sent.Should().Equal(sent);
    }

    [Theory]
    [InlineData("sendKey", "{}")]
    [InlineData("sendKey", """{"key":"menu"}""")]
    [InlineData("sendKey", """{"sendKey":"siri"}""")]
    [InlineData("sendKey", """{"sendKey":{"key":"siri"} }""")]
    [InlineData("sendKey", "not json")]
    [InlineData("sendKey", """["menu"]""")]
    [InlineData("skip", """{"skip":"up"}""")]
    [InlineData("launch", """{"launch":""}""")]
    [InlineData("setText", """{"setText":5}""")]
    [InlineData("setShuffle", """{"setShuffle":"yes"}""")]
    [InlineData("setRepeat", """{"setRepeat":"once"}""")]
    public async Task A_raw_command_with_a_wrong_payload_is_refused(string name, string payload)
    {
        using var host = new ObservedHost();
        var companion = new FakeCompanion();
        await using var plugin = await StartedAsync(host, companion, new FakeNowPlaying());

        var act = () => plugin.SendDeviceCommandAsync(DeviceId, name, payload, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        companion.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unknown_raw_command_and_a_foreign_device_are_refused()
    {
        using var host = new ObservedHost();
        await using var plugin = await StartedAsync(host, new FakeCompanion(), null);

        var unknown = () => plugin.SendDeviceCommandAsync(DeviceId, "reboot", "{}", CancellationToken.None);
        var foreign = () => plugin.SendDeviceCommandAsync("tv-2", Commands.Power(true), CancellationToken.None);

        await unknown.Should().ThrowAsync<NotSupportedException>();
        await foreign.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tv-2*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Losing_either_link_closes_both_and_connects_again(bool companionCloses)
    {
        using var host = new ObservedHost();
        var opened = new List<(FakeCompanion Companion, FakeNowPlaying NowPlaying)>();
        await using var plugin = Plugin(host, new FakeConnector(() =>
        {
            lock (opened)
            {
                opened.Add((new FakeCompanion(), new FakeNowPlaying()));
                return new AppleTvSession(opened[^1].Companion, opened[^1].NowPlaying);
            }
        }));
        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(true);

        if (companionCloses) opened[0].Companion.Close();
        else opened[0].NowPlaying.Close();

        await host.Signal.UntilAsync(
            () => host.Recorded.AvailabilityChanges.Select(a => a.Online).SequenceEqual([true, false, true]), "offline and online again");
        opened[0].Companion.Disposed.Should().BeTrue();
        opened[0].NowPlaying.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task An_Apple_TV_that_does_not_answer_is_tried_again_and_the_health_says_why()
    {
        using var host = new ObservedHost();
        var reachable = false;
        await using var plugin = Plugin(host, new FakeConnector(() => Volatile.Read(ref reachable)
            ? new AppleTvSession(new FakeCompanion(), null)
            : throw new AppleTvUnreachableException("It does not answer.")));
        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(false);
        var health = plugin.GetHealth();

        Volatile.Write(ref reachable, true);
        await host.OnlineAsync(true);

        health.Should().Match<PluginHealthReport>(h => h.Status == PluginHealthStatus.Degraded && h.Message == "It does not answer.");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task Only_the_replica_with_the_lease_connects_and_the_other_forwards_commands()
    {
        var shared = new SharedOwnership();
        using var firstHost = new ObservedHost();
        using var secondHost = new ObservedHost();
        var firstOwnership = shared.ForReplica();
        var secondOwnership = shared.ForReplica();
        var companion = new FakeCompanion();
        var secondConnector = new FakeConnector(() => new AppleTvSession(new FakeCompanion(), null));
        await using var first = Plugin(firstHost.With<IPluginConnectionOwnership>(firstOwnership), new FakeConnector(() => new AppleTvSession(companion, null)));
        await using var second = Plugin(secondHost.With<IPluginConnectionOwnership>(secondOwnership), secondConnector);
        (firstOwnership.Plugin, secondOwnership.Plugin) = (first, second);
        await first.StartAsync(CancellationToken.None);
        await firstHost.OnlineAsync(true);
        await second.StartAsync(CancellationToken.None);
        await FollowingAsync(second);

        await second.SendDeviceCommandAsync(DeviceId, Commands.Source("Netflix"), CancellationToken.None);
        await second.SendDeviceCommandAsync(DeviceId, "sendKey", """{"sendKey":{"key":"home"} }""", CancellationToken.None);
        var published = firstHost.Recorded.CanonicalStateChanges.Count;
        await second.TriggerResyncAsync(CancellationToken.None);
        await firstHost.Signal.UntilAsync(() => firstHost.Recorded.CanonicalStateChanges.Count > published, "the resync");

        companion.Sent.Should().Equal("launch com.netflix.Netflix", "press Home");
        secondConnector.Attempts.Should().Be(0);
        second.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        secondHost.Recorded.AvailabilityChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_lost_lease_closes_the_connection_without_reporting_the_device_offline()
    {
        var shared = new SharedOwnership();
        using var host = new ObservedHost();
        var ownership = shared.ForReplica();
        var companion = new FakeCompanion();
        await using var plugin = Plugin(host.With<IPluginConnectionOwnership>(ownership), new FakeConnector(() => new AppleTvSession(companion, null)));
        ownership.Plugin = plugin;
        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(true);

        shared.Take(DeviceId);
        await using var peer = await shared.ForReplica().TryAcquireAsync(DeviceId);
        await companion.Closed.WaitAsync(TimeSpan.FromSeconds(20));
        await FollowingAsync(plugin);

        host.Recorded.AvailabilityChanges.Should().NotContain(a => !a.Online);
        companion.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Stopping_releases_the_lease_and_closes_the_connection()
    {
        var shared = new SharedOwnership();
        using var host = new ObservedHost();
        var companion = new FakeCompanion();
        await using var plugin = Plugin(
            host.With<IPluginConnectionOwnership>(shared.ForReplica()), new FakeConnector(() => new AppleTvSession(companion, null)));
        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(true);

        await plugin.StopAsync(CancellationToken.None);

        shared.IsHeld(DeviceId).Should().BeFalse();
        companion.Disposed.Should().BeTrue();
        host.Online.Should().BeTrue();
    }

    private static AppleTvPlugin Patient(ObservedHost host, IAppleTvConnector connector) => new(Guid.NewGuid(), Config(), host)
    {
        Connector = connector,
        ProbeInterval = TimeSpan.FromHours(1),
        LeaseRetryInterval = TimeSpan.FromHours(1),
        ReconnectDelay = TimeSpan.FromHours(1),
        FirstReconnectDelay = TimeSpan.FromHours(1),
    };

    [Fact]
    public async Task The_holder_keeps_the_lease_between_attempts_and_the_other_replica_stays_a_healthy_follower()
    {
        var shared = new SharedOwnership();
        using var firstHost = new ObservedHost();
        using var secondHost = new ObservedHost();
        var firstOwnership = shared.ForReplica();
        var secondOwnership = shared.ForReplica();
        var secondConnector = new FakeConnector(() => new AppleTvSession(new FakeCompanion(), null));
        await using var first = Patient(firstHost.With<IPluginConnectionOwnership>(firstOwnership),
            new FakeConnector(() => throw new AppleTvUnreachableException("It does not answer.")));
        await using var second = Patient(secondHost.With<IPluginConnectionOwnership>(secondOwnership), secondConnector);
        (firstOwnership.Plugin, secondOwnership.Plugin) = (first, second);
        await first.StartAsync(CancellationToken.None);
        await firstHost.OnlineAsync(false);
        await second.StartAsync(CancellationToken.None);

        var act = () => second.SendDeviceCommandAsync(DeviceId, Commands.Power(true), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*answered*failure*");
        shared.HolderCalls.Should().Be(1);
        shared.IsHeld(DeviceId).Should().BeTrue();
        first.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        second.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        secondConnector.Attempts.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lease_lost_with_or_without_a_connection_makes_a_healthy_follower_at_once(bool connected)
    {
        var shared = new SharedOwnership();
        using var host = new ObservedHost();
        await using var plugin = Patient(host.With<IPluginConnectionOwnership>(shared.ForReplica()), new FakeConnector(() => connected
            ? new AppleTvSession(new FakeCompanion(), null)
            : throw new AppleTvUnreachableException("It does not answer.")));
        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(connected);

        shared.Fence(DeviceId);
        await FollowingAsync(plugin);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        host.Recorded.AvailabilityChanges.Should().ContainSingle();
    }

    private sealed class HangingConnector : IAppleTvConnector
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AppleTvSession> ConnectAsync(AppleTvSettings settings, CancellationToken cancellationToken)
        {
            Reached.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                Cancelled.TrySetResult();
            }

            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task A_lease_lost_while_connecting_ends_the_attempt_without_reporting_the_device_offline()
    {
        var shared = new SharedOwnership();
        using var host = new ObservedHost();
        var connector = new HangingConnector();
        await using var plugin = Patient(host.With<IPluginConnectionOwnership>(shared.ForReplica()), connector);
        await plugin.StartAsync(CancellationToken.None);
        await connector.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20));

        shared.Fence(DeviceId);
        await connector.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await FollowingAsync(plugin);

        host.Recorded.AvailabilityChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_request_for_the_lease_is_repeated_like_a_refused_one()
    {
        var shared = new SharedOwnership { AcquireFailure = new InvalidOperationException("no database") };
        using var host = new ObservedHost();
        await using var plugin = new AppleTvPlugin(Guid.NewGuid(), Config(), host.With<IPluginConnectionOwnership>(shared.ForReplica()))
        {
            Connector = new FakeConnector(() => new AppleTvSession(new FakeCompanion(), null)),
            LeaseRetryInterval = TimeSpan.FromMilliseconds(1),
            FirstReconnectDelay = TimeSpan.FromHours(1),
            LongestReconnectDelay = TimeSpan.FromHours(1),
        };

        await plugin.StartAsync(CancellationToken.None);

        await host.OnlineAsync(true);
    }

    [Fact]
    public async Task A_state_Reeve_does_not_take_marks_the_device_offline_and_connects_again()
    {
        using var host = new ObservedHost { NextStateFailure = new InvalidOperationException("no database") };
        await using var plugin = new AppleTvPlugin(Guid.NewGuid(), Config(), host)
        {
            Connector = new FakeConnector(() => new AppleTvSession(new FakeCompanion(), null)),
            FirstReconnectDelay = TimeSpan.FromMilliseconds(1),
            LongestReconnectDelay = TimeSpan.FromHours(1),
        };

        await plugin.StartAsync(CancellationToken.None);

        await host.StateAsync(_ => true, "a state");
        host.Recorded.AvailabilityChanges.Select(a => a.Online).Should().Equal(true, false, true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_command_cut_off_by_a_stop_may_have_run_and_one_still_waiting_did_not(bool forwarded)
    {
        var shared = new SharedOwnership();
        using var firstHost = new ObservedHost();
        using var secondHost = new ObservedHost();
        var ownership = shared.ForReplica();
        var companion = new FakeCompanion { Stuck = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var holder = Patient(firstHost.With<IPluginConnectionOwnership>(ownership),
            new FakeConnector(() => new AppleTvSession(companion, null)));
        await using var follower = Patient(secondHost.With<IPluginConnectionOwnership>(shared.ForReplica()),
            new FakeConnector(() => throw new InvalidOperationException()));
        ownership.Plugin = holder;
        await holder.StartAsync(CancellationToken.None);
        await firstHost.OnlineAsync(true);
        await follower.StartAsync(CancellationToken.None);
        var target = forwarded ? follower : holder;
        var running = target.SendDeviceCommandAsync(DeviceId, "sendKey", """{"sendKey":{"key":"up"} }""", CancellationToken.None);
        await companion.Stuck.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var waiting = holder.SendDeviceCommandAsync(DeviceId, Commands.Power(true), CancellationToken.None);

        await holder.StopAsync(CancellationToken.None);

        await running.Awaiting(r => r).Should().ThrowAsync<TimeoutException>().WithMessage("*may have been*");
        await waiting.Awaiting(w => w).Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
    }

    [Fact]
    public async Task A_command_its_caller_gives_up_on_may_have_run()
    {
        using var host = new ObservedHost();
        var companion = new FakeCompanion { Stuck = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var plugin = await StartedAsync(host, companion, null);
        using var caller = new CancellationTokenSource();
        var running = plugin.SendDeviceCommandAsync(DeviceId, "sendKey", """{"sendKey":{"key":"up"} }""", caller.Token);
        await companion.Stuck.Task.WaitAsync(TimeSpan.FromSeconds(20));

        await caller.CancelAsync();

        await running.Awaiting(r => r).Should().ThrowAsync<TimeoutException>().WithMessage("*may have been carried out*");
    }

    [Fact]
    public async Task A_resync_reads_the_apps_again()
    {
        using var host = new ObservedHost();
        var companion = new FakeCompanion();
        await using var plugin = Patient(host, new FakeConnector(() => new AppleTvSession(companion, null)));
        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(_ => true, "a first state");
        companion.Apps = new Dictionary<string, string> { ["com.apple.TVMusic"] = "Music" };

        await plugin.TriggerResyncAsync(CancellationToken.None);

        await host.Signal.UntilAsync(() => host.Recorded.CapabilityChanges.Count == 2, "the new apps");
        companion.AppReads.Should().Be(1);
    }

    private static async Task FollowingAsync(AppleTvPlugin plugin)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!plugin.GetHealth().Message!.Contains("Another replica", StringComparison.Ordinal))
        {
            patience.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }
}
