using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA.Tests;
using Xunit;

namespace Reeve.Plugins.DenonAvr.Tests;

public class DenonAvrPluginTests
{
    [Theory]
    [InlineData("")]
    [InlineData("http://192.0.2.40")]
    [InlineData("192.0.2.40:8080")]
    [InlineData("192.0.2.40/goform")]
    [InlineData("010.0.0.1")]
    [InlineData("127.1")]
    [InlineData("010.0.0.1.")]
    [InlineData("127.0.0.1.")]
    [InlineData("0x7f000001")]
    [InlineData("2130706433")]
    [InlineData("avr.0x7f")]
    [InlineData("::ffff:010.0.0.1")]
    [InlineData("fe80::1%eth0")]
    [InlineData("[fd00::20]")]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.250")]
    [InlineData("255.255.255.255")]
    [InlineData("0.0.0.0")]
    [InlineData("ff02::1")]
    [InlineData("::")]
    [InlineData("::ffff:224.0.0.1")]
    public async Task An_address_that_is_not_a_plain_host_is_reported_and_nothing_is_contacted(string address)
    {
        var receiver = new ScriptedReceiver();
        var (plugin, _) = await TestHost.StartAsync(receiver, ("Host", address));
        await using var _1 = plugin;

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
        plugin.GetHealth().Message.Should().Contain("address");
        receiver.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("010.0.0.1", "leading zero")]
    [InlineData("127.1", "short form")]
    [InlineData("239.255.255.250", "multicast")]
    [InlineData("http://192.0.2.40", "scheme")]
    public async Task A_refused_address_is_told_what_is_wrong_with_it_without_repeating_it(string address, string reason)
    {
        var (plugin, _) = await TestHost.StartAsync(new ScriptedReceiver(), ("Host", address));
        await using var _1 = plugin;

        plugin.GetHealth().Message.Should().Contain(reason).And.NotContain(address);
    }

    [Theory]
    [InlineData("192.0.2.40")]
    [InlineData("fd00::20")]
    [InlineData("avr.home.example")]
    [InlineData("avr.home.example.")]
    [InlineData("3rd-floor-avr")]
    public async Task A_host_name_or_address_literal_is_contacted(string address)
    {
        var (plugin, _) = await TestHost.StartAsync(new ScriptedReceiver(), ("Host", address));
        await using var _1 = plugin;

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_switch_that_is_neither_true_nor_false_is_reported()
    {
        var (plugin, _) = await TestHost.StartAsync(new ScriptedReceiver(), ("Zone2", "yes"));
        await using var _1 = plugin;

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
        plugin.GetHealth().Message.Should().Contain("Zone2");
    }

    [Theory]
    [InlineData("0", 2)]
    [InlineData("100000", 3600)]
    [InlineData("15", 15)]
    public void A_poll_interval_outside_the_range_is_moved_to_its_nearest_bound(string configured, int used)
    {
        var (options, error) = DenonAvrPlugin.ReadOptions(
            TestHost.Config(("PollIntervalSeconds", configured)), NullLogger.Instance, Guid.NewGuid());

        error.Should().BeNull();
        options!.PollInterval.Should().Be(TimeSpan.FromSeconds(used));
    }

    [Fact]
    public async Task Without_the_http_permission_the_plugin_says_what_is_missing()
    {
        var plugin = new DenonAvrPlugin(Guid.NewGuid(), TestHost.Config(), new FakePluginHostServices());
        await using var _ = plugin;
        await plugin.StartAsync(default);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
        plugin.GetHealth().Message.Should().Contain("http.outbound");
    }

    [Fact]
    public async Task A_receiver_that_stops_answering_goes_offline_and_comes_back()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, host) = await TestHost.StartAsync(receiver, ("Zone2", "true"));
        await using var _ = plugin;

        receiver.Unreachable = true;
        await plugin.TriggerResyncAsync(default);

        host.DeviceEventSink.AvailabilityChanges.Where(a => !a.Online).Select(a => a.DeviceSourceId)
            .Should().BeEquivalentTo("main", "zone2");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        plugin.GetHealth().Message.Should().Contain("192.0.2.40");

        receiver.Unreachable = false;
        await plugin.TriggerResyncAsync(default);

        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeTrue();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_zone_the_receiver_does_not_have_is_named_and_the_others_still_work()
    {
        var (plugin, host) = await TestHost.StartAsync(new ScriptedReceiver { HasZone2 = false }, ("Zone2", "true"));
        await using var _ = plugin;

        host.DeviceEventSink.Discovered.Select(d => d.SourceId).Should().Equal("main");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        plugin.GetHealth().Message.Should().Contain("zone 2");
    }

    [Fact]
    public async Task A_zone_that_disappears_goes_offline_alone_and_is_forgiven_when_it_returns()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, host) = await TestHost.StartAsync(receiver, ("Zone2", "true"));
        await using var _ = plugin;

        receiver.HasZone2 = false;
        await plugin.TriggerResyncAsync(default);
        host.DeviceEventSink.AvailabilityChanges.Where(a => !a.Online).Select(a => a.DeviceSourceId).Should().Equal("zone2");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);

        receiver.HasZone2 = true;
        await plugin.TriggerResyncAsync(default);
        host.DeviceEventSink.AvailabilityChanges.Last(a => a.DeviceSourceId == "zone2").Online.Should().BeTrue();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Theory]
    [InlineData("<rx></rx>")]
    [InlineData("<html><body>Access Error</body></html>")]
    [InlineData("not xml")]
    [InlineData("<rx><error>2</error><error>2</error><error>2</error><error>2</error><error>2</error></rx>")]
    public async Task An_answer_that_is_not_the_expected_document_marks_the_receiver_offline(string answer)
    {
        var receiver = new ScriptedReceiver();
        var (plugin, host) = await TestHost.StartAsync(receiver);
        await using var _ = plugin;

        receiver.Intercept = (request, _) => Task.FromResult(
            request.PathAndQuery == "/goform/AppCommand.xml"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) }
                : null);
        await plugin.TriggerResyncAsync(default);

        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeFalse();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        plugin.GetHealth().Message.Should().Contain("could not be read");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Forbidden")]
    [InlineData(HttpStatusCode.OK, "<html><body>Setup</body></html>")]
    [InlineData(HttpStatusCode.OK, "<Device_Info><ModelName>HEOS</ModelName></Device_Info>")]
    public async Task A_receiver_of_port_8080_is_found_whatever_port_80_answers(HttpStatusCode status, string body)
    {
        var receiver = new ScriptedReceiver
        {
            Intercept = (request, _) => Task.FromResult(
                request.Port == 80 ? new HttpResponseMessage(status) { Content = new StringContent(body) } : null),
        };
        var (plugin, host) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;

        host.Latest("main").Source.Should().Be("Projector");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_receiver_that_was_still_starting_is_identified_again()
    {
        var receiver = new ScriptedReceiver
        {
            Intercept = (request, _) => request.Port == 80
                ? Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.Forbidden))
                : throw new HttpRequestException("Connection refused"),
        };
        var (plugin, host) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);

        receiver.Intercept = null;
        await plugin.TriggerResyncAsync(default);

        host.Latest("main").Source.Should().Be("Projector");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task The_port_that_answers_with_something_else_is_named()
    {
        var receiver = new ScriptedReceiver
        {
            Intercept = (request, _) => request.Port == 8080
                ? Task.FromResult<HttpResponseMessage?>(
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body>NAS</body></html>") })
                : throw new HttpRequestException("Connection refused"),
        };
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;

        plugin.GetHealth().Message.Should().Contain("port 8080 answers, but not as a receiver");
    }

    [Fact]
    public void A_document_type_definition_is_not_processed()
    {
        DenonAvrXml.ParseRoot("<!DOCTYPE rx [<!ENTITY a 'b'>]><rx>&a;</rx>").Should().BeNull();
        DenonAvrXml.ParseRoot("<!DOCTYPE rx><rx/>").Should().NotBeNull();
    }

    [Fact]
    public async Task A_zone_whose_offline_event_failed_is_reported_offline_again()
    {
        var receiver = new ScriptedReceiver();
        var recorded = new FakePluginHostServices().With<IHttpEgress>(receiver);
        var failures = 1;
        var sink = Intercepting<IDeviceEventSink>.Wrap(recorded.DeviceEvents, (method, arguments) =>
            method == nameof(IDeviceEventSink.DeviceAvailabilityChangedAsync) && arguments.Contains(false) && failures-- > 0
                ? Task.FromException(new InvalidOperationException("the host is busy"))
                : null);
        var host = Intercepting<IPluginHostServices>.Wrap(recorded, (method, _) => method == "get_DeviceEvents" ? sink : null);
        await using var plugin = new DenonAvrPlugin(Guid.NewGuid(), TestHost.Config(), host) { ReadingGap = TimeSpan.Zero };
        await plugin.StartAsync(default);
        await plugin.TriggerResyncAsync(default);

        receiver.Unreachable = true;
        await plugin.TriggerResyncAsync(default);
        await plugin.TriggerResyncAsync(default);

        recorded.DeviceEventSink.AvailabilityChanges.Should().Contain(a => a.DeviceSourceId == "main" && !a.Online);
    }

    [Fact]
    public async Task Two_sources_renamed_alike_keep_their_own_names()
    {
        var (plugin, host) = await TestHost.StartAsync(new ScriptedReceiver { BluRayName = "CD" });
        await using var _ = plugin;

        host.Discovered("main").Source!.AllowedValues.Should().Equal("Blu-ray", "CD", "HEOS Music");
        host.Latest("main").Source.Should().Be("Blu-ray");
    }

    [Fact]
    public async Task The_network_code_shows_as_the_listed_online_music_source()
    {
        var (plugin, host) = await TestHost.StartAsync(new ScriptedReceiver { NetworkFunction = "Online Music", Source = "NET" });
        await using var _ = plugin;

        host.Latest("main").Source.Should().Be("HEOS Music");
    }

    [Fact]
    public async Task A_source_renamed_on_the_receiver_replaces_the_published_source_list()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, host) = await TestHost.StartAsync(receiver);
        await using var _ = plugin;
        host.Latest("main").Source.Should().Be("Projector");

        receiver.BluRayName = "Cinema";
        await plugin.TriggerResyncAsync(default);

        host.Latest("main").Source.Should().Be("Cinema");
        host.DeviceEventSink.CapabilityChanges.Last(c => c.DeviceSourceId == "main").Descriptor.Capabilities
            .Single(c => c.Key == "mediaplayer.source").AllowedTokens
            .Should().Equal("Cinema", "CD", "HEOS Music");
    }

    [Fact]
    public async Task An_unchanged_reading_does_not_publish_the_capabilities_again()
    {
        var (plugin, host) = await TestHost.StartAsync(new ScriptedReceiver());
        await using var _ = plugin;

        await plugin.TriggerResyncAsync(default);

        host.DeviceEventSink.CapabilityChanges.Should().ContainSingle();
    }

    [Fact]
    public async Task A_replica_without_the_lease_contacts_nothing_and_forwards_commands_to_the_holder()
    {
        var receiver = new ScriptedReceiver();
        var ownership = new RefusingOwnership();
        var host = new FakePluginHostServices().With<IHttpEgress>(receiver).With<IPluginConnectionOwnership>(ownership);
        var plugin = new DenonAvrPlugin(Guid.NewGuid(), TestHost.Config(), host) { ReadingGap = TimeSpan.Zero };
        await using var _ = plugin;
        await plugin.StartAsync(default);

        var command = TestHost.Command(DeviceCommandValue.Toggle("mediaplayer.isOn", true));
        await plugin.SendDeviceCommandAsync("main", command, default);

        receiver.Requests.Should().BeEmpty();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        ownership.Forwarded.Should().ContainSingle().Which.Should().Be(("receiver", "main", command));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replica_refused_at_the_start_takes_the_receiver_once_it_gets_the_lease(bool serviceFails)
    {
        var receiver = new ScriptedReceiver();
        var ownership = new GrantingOwnership { RefusalsLeft = 2, RefuseByFailing = serviceFails };
        var host = new FakePluginHostServices().With<IHttpEgress>(receiver).With<IPluginConnectionOwnership>(ownership);
        await using var plugin = new DenonAvrPlugin(Guid.NewGuid(), TestHost.Config(), host)
        {
            LeaseRetryInterval = TimeSpan.FromMilliseconds(10),
            ReadingGap = TimeSpan.Zero,
        };
        var read = receiver.NextReadingAsync();

        await plugin.StartAsync(default);
        await read;
        await plugin.TriggerResyncAsync(default);

        plugin.Receiver.Should().NotBeNull();
        plugin.GetHealth().Message.Should().Contain("online");
        ownership.Granted.Should().ContainSingle();
    }

    [Fact]
    public async Task The_diagnostics_name_the_interface_and_the_raw_reading_of_each_zone()
    {
        var (plugin, _) = await TestHost.StartAsync(new ScriptedReceiver(), ("Zone2", "true"));
        await using var _1 = plugin;

        var data = await plugin.CollectAsync(default);

        data.Should().Contain("httpPort", 8080).And.Contain("interface", "commands")
            .And.Contain("model", "AVR-X2700H").And.Contain("online", true).And.Contain("telnetConnected", false);
        var zones = data["zones"].Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>().Subject;
        zones["main"].Should().BeAssignableTo<IReadOnlyDictionary<string, object?>>()
            .Which.Should().Contain("source", "BD").And.Contain("volumeDecibel", -35.0);
        zones.Should().ContainKey("zone2");
    }

    [Fact]
    public async Task A_lost_lease_drops_the_receiver_without_marking_it_offline()
    {
        var clock = new ManualTimeProvider();
        var ownership = new GrantingOwnership();
        var host = new FakePluginHostServices()
            .With<IHttpEgress>(new ScriptedReceiver()).With<IPluginConnectionOwnership>(ownership);
        var plugin = new DenonAvrPlugin(Guid.NewGuid(), TestHost.Config(), host)
        {
            Clock = clock,
            LeaseRetryInterval = TimeSpan.FromDays(1),
        };
        await using var _ = plugin;
        await plugin.StartAsync(default);
        await plugin.TriggerResyncAsync(default);
        var lease = ownership.Granted.Should().ContainSingle().Subject;

        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromSeconds(30));
        lease.Lose();
        clock.Advance(TimeSpan.FromSeconds(30));
        await lease.Released;

        plugin.Receiver.Should().BeNull();
        host.DeviceEventSink.AvailabilityChanges.Should().OnlyContain(a => a.Online);
    }

    [Fact]
    public async Task A_command_stops_between_its_steps_when_the_lease_is_lost()
    {
        var clock = new ManualTimeProvider();
        var ownership = new GrantingOwnership();
        var receiver = new ScriptedReceiver();
        var host = new FakePluginHostServices().With<IHttpEgress>(receiver).With<IPluginConnectionOwnership>(ownership);
        await using var plugin = new DenonAvrPlugin(Guid.NewGuid(), TestHost.Config(), host)
        {
            Clock = clock,
            LeaseRetryInterval = TimeSpan.FromDays(1),
            ReadingGap = TimeSpan.Zero,
        };
        await plugin.StartAsync(default);
        await plugin.TriggerResyncAsync(default);
        var lease = ownership.Granted.Should().ContainSingle().Subject;
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromSeconds(30));
        receiver.Intercept = async (request, _) =>
        {
            if (!request.PathAndQuery.Contains("formiPhoneAppPower", StringComparison.Ordinal)) return null;
            lease.Lose();
            clock.Advance(TimeSpan.FromSeconds(30));
            await lease.Released;
            return null;
        };

        var act = () => plugin.SendDeviceCommandAsync("main", new DeviceCommand(DeviceType.MediaPlayer,
            [DeviceCommandValue.Toggle("mediaplayer.isOn", true), DeviceCommandValue.Number("mediaplayer.volume", 40)]), default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*gave up*1 of its 2 steps*");
        receiver.Requests.Should().NotContain(r => r.PathAndQuery.Contains("formiPhoneAppVolume"));
    }

    [Fact]
    public async Task A_stop_waits_for_the_release_of_a_lost_lease()
    {
        var clock = new ManualTimeProvider();
        var ownership = new GrantingOwnership { HoldReleases = true };
        var host = new FakePluginHostServices()
            .With<IHttpEgress>(new ScriptedReceiver()).With<IPluginConnectionOwnership>(ownership);
        var plugin = new DenonAvrPlugin(Guid.NewGuid(), TestHost.Config(), host) { Clock = clock };
        await plugin.StartAsync(default);
        await plugin.TriggerResyncAsync(default);
        var lease = ownership.Granted.Should().ContainSingle().Subject;
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromSeconds(30));
        lease.Lose();
        clock.Advance(TimeSpan.FromSeconds(30));
        await lease.Released;

        var stop = plugin.StopAsync(default);
        stop.IsCompleted.Should().BeFalse();
        lease.FinishRelease();
        await stop;
        await plugin.DisposeAsync();
        await plugin.DisposeAsync();

        ownership.Granted.Should().ContainSingle();
    }

    [Fact]
    public async Task A_reading_in_progress_when_the_plugin_stops_publishes_nothing()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, host) = await TestHost.StartAsync(receiver);
        var connected = plugin.Receiver!;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Intercept = async (_, ct) =>
        {
            asked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        };
        var resync = plugin.TriggerResyncAsync(default);
        await asked.Task;
        var published = host.DeviceEventSink.CanonicalStateChanges.Count;

        await plugin.DisposeAsync();
        await resync;
        await connected.PollOnceAsync(default);

        host.DeviceEventSink.CanonicalStateChanges.Count.Should().Be(published);
        host.DeviceEventSink.AvailabilityChanges.Should().OnlyContain(a => a.Online);
    }

    [Fact]
    public async Task A_change_pushed_over_telnet_is_read_without_waiting_for_the_next_poll()
    {
        using var telnet = StartTelnet();
        var receiver = new ScriptedReceiver();
        await using var plugin = WithTelnet(receiver, telnet);
        await plugin.StartAsync(default);
        using var connection = await telnet.AcceptTcpClientAsync();

        await PushedChangesAreReadAsync(connection, receiver);
    }

    [Fact]
    public async Task Many_pushed_lines_cause_one_reading_in_each_gap()
    {
        var clock = new ManualTimeProvider();
        using var telnet = StartTelnet();
        var receiver = new ScriptedReceiver();
        var host = new FakePluginHostServices().With<IHttpEgress>(receiver);
        await using var plugin = new DenonAvrPlugin(
            Guid.NewGuid(), TestHost.Config(("Host", "127.0.0.1"), ("UseTelnet", "true")), host)
        {
            Clock = clock,
            Endpoints = new DenonAvrEndpoints([80, 8080], ((IPEndPoint)telnet.LocalEndpoint).Port),
        };
        var first = receiver.NextReadingAsync();
        await plugin.StartAsync(default);
        using var connection = await telnet.AcceptTcpClientAsync();
        await first;
        await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes("MV10\r"));
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        var read = receiver.NextReadingAsync();
        for (var volume = 11; volume < 60; volume++)
            await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"MV{volume}\r"));

        read.IsCompleted.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(1));
        await read;
    }

    [Fact]
    public async Task A_receiver_that_dropped_off_the_network_gets_a_new_telnet_connection()
    {
        using var telnet = StartTelnet();
        var receiver = new ScriptedReceiver();
        await using var plugin = WithTelnet(receiver, telnet);
        await plugin.StartAsync(default);
        await plugin.TriggerResyncAsync(default);
        using var first = await telnet.AcceptTcpClientAsync();
        await PushedChangesAreReadAsync(first, receiver);

        receiver.Unreachable = true;
        await plugin.TriggerResyncAsync(default);

        using var second = await telnet.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(30));
        second.Connected.Should().BeTrue();
    }

    private static async Task PushedChangesAreReadAsync(TcpClient connection, ScriptedReceiver receiver)
    {
        for (var volume = 10; volume < 10 + TestHost.MoreThanTheReadingsOfAStart; volume++)
        {
            var read = receiver.NextReadingAsync();
            await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"MVMAX 98\rMV{volume}\r"));
            await read;
        }
    }

    private static TcpListener StartTelnet()
    {
        var telnet = new TcpListener(IPAddress.Loopback, 0);
        telnet.Start();
        return telnet;
    }

    private static DenonAvrPlugin WithTelnet(ScriptedReceiver receiver, TcpListener telnet) =>
        new(Guid.NewGuid(), TestHost.Config(("Host", "127.0.0.1"), ("UseTelnet", "true")),
            new FakePluginHostServices().With<IHttpEgress>(receiver))
        {
            Endpoints = new DenonAvrEndpoints([80, 8080], ((IPEndPoint)telnet.LocalEndpoint).Port),
            TelnetReconnectInterval = TimeSpan.FromMilliseconds(1),
            ReadingGap = TimeSpan.Zero,
        };

    [Theory]
    [InlineData("MV455", true)]
    [InlineData("MVMAX 98", false)]
    [InlineData("SIBD", true)]
    [InlineData("Z2ON", true)]
    [InlineData("PWSTANDBY", true)]
    [InlineData("MSDOLBY DIGITAL", true)]
    [InlineData("CVFL 50", false)]
    [InlineData("PSBAS 50", false)]
    public void Only_lines_about_power_volume_source_and_sound_mode_ask_for_a_new_reading(string line, bool asks)
    {
        DenonAvrTelnetListener.IsStateEvent(line).Should().Be(asks);
    }

    private sealed class RefusingOwnership : IPluginConnectionOwnership
    {
        public List<(string Resource, string SourceId, DeviceCommand Command)> Forwarded { get; } = [];

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken ct = default) =>
            Task.FromResult<IPluginConnectionLease?>(null);

        public Task SendDeviceCommandToHolderAsync(
            string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            Forwarded.Add((resourceId, deviceSourceId, command));
            return Task.CompletedTask;
        }
    }

    private sealed class GrantingOwnership : IPluginConnectionOwnership
    {
        public List<Lease> Granted { get; } = [];

        public bool HoldReleases { get; init; }

        public int RefusalsLeft { get; set; }

        public bool RefuseByFailing { get; init; }

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken ct = default)
        {
            if (RefusalsLeft-- > 0)
                return RefuseByFailing
                    ? Task.FromException<IPluginConnectionLease?>(new InvalidOperationException("no lease service"))
                    : Task.FromResult<IPluginConnectionLease?>(null);
            var lease = new Lease(resourceId);
            if (!HoldReleases) lease.FinishRelease();
            Granted.Add(lease);
            return Task.FromResult<IPluginConnectionLease?>(lease);
        }
    }

    private sealed class Lease(string resourceId) : IPluginConnectionLease
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource mayRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool lost;

        public string ResourceId => resourceId;

        public Task Released => released.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public void Lose() => lost = true;

        public void FinishRelease() => mayRelease.TrySetResult();

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(!lost);

        public async ValueTask DisposeAsync()
        {
            released.TrySetResult();
            await mayRelease.Task;
        }
    }
}
