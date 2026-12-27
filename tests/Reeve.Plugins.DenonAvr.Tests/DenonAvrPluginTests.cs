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
    [InlineData("192.0.2.40")]
    [InlineData("fd00::20")]
    [InlineData("avr.home.example")]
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
        var plugin = new DenonAvrPlugin(Guid.NewGuid(), TestHost.Config(), host);
        await using var _ = plugin;
        await plugin.StartAsync(default);

        var command = TestHost.Command(DeviceCommandValue.Toggle("mediaplayer.isOn", true));
        await plugin.SendDeviceCommandAsync("main", command, default);

        receiver.Requests.Should().BeEmpty();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        ownership.Forwarded.Should().ContainSingle().Which.Should().Be(("receiver", "main", command));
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
    public async Task A_change_pushed_over_telnet_is_read_without_waiting_for_the_next_poll()
    {
        using var telnet = new TcpListener(IPAddress.Loopback, 0);
        telnet.Start();
        var receiver = new ScriptedReceiver { Volume = "-35.0" };
        var host = new FakePluginHostServices().With<IHttpEgress>(receiver);
        var plugin = new DenonAvrPlugin(Guid.NewGuid(), TestHost.Config(("Host", "127.0.0.1"), ("UseTelnet", "true")), host)
        {
            Endpoints = new DenonAvrEndpoints([80, 8080], ((IPEndPoint)telnet.LocalEndpoint).Port),
        };
        await using var _ = plugin;
        await plugin.StartAsync(default);
        using var connection = await telnet.AcceptTcpClientAsync();
        await plugin.TriggerResyncAsync(default);
        host.Latest("main").Volume.Should().Be(45);

        var read = receiver.NextRequestAsync(r => r.Body is { } body && body.Contains("GetAllZoneVolume"));
        receiver.Volume = "-20.0";
        await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes("MVMAX 98\rMV60\r"));
        await read;
        await plugin.TriggerResyncAsync(default);

        host.Latest("main").Volume.Should().Be(60);
    }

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

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken ct = default)
        {
            var lease = new Lease(resourceId);
            Granted.Add(lease);
            return Task.FromResult<IPluginConnectionLease?>(lease);
        }
    }

    private sealed class Lease(string resourceId) : IPluginConnectionLease
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool lost;

        public string ResourceId => resourceId;

        public Task Released => released.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public void Lose() => lost = true;

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(!lost);

        public ValueTask DisposeAsync()
        {
            released.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
