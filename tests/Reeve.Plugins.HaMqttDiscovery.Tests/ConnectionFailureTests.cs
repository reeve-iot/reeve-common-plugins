using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class ConnectionFailureTests
{
    [Fact]
    public async Task A_connection_that_fails_to_close_is_reported_and_the_plugin_still_stops()
    {
        var harness = await PluginHarness.StartAsync(connection: new ConnectionThatFailsToClose());

        await harness.Plugin.StopAsync(default);

        harness.Plugin.Ingesting.Should().BeFalse();
        harness.Warnings.Should().ContainSingle().Which.Should().Contain("Closing the MQTT connection failed.");
    }

    [Fact]
    public async Task A_lease_loop_that_fails_reports_the_failure_and_releases_what_it_holds()
    {
        var ownership = new FailingLeaseOwnership();
        var harness = PluginHarness.Create(ownership: ownership, ownershipInterval: TimeSpan.FromMilliseconds(1));

        await harness.Plugin.StartAsync(default);
        await ownership.Retrying.WaitAsync(TimeSpan.FromSeconds(5));

        var health = harness.Plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Be("The ingest lease loop failed (InvalidOperationException); retrying.");
        harness.Errors.Should().ContainSingle().Which.Should().Contain("The ingest lease loop failed; it releases what it holds and retries.");
        harness.Plugin.Ingesting.Should().BeFalse();
        await harness.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_login_the_broker_refuses_is_named_in_the_health()
    {
        var connection = Substitute.For<IMqttConnection>();
        connection.ConnectRefusal.Returns(MqttConnectRefusal.Login);
        var config = LoneReplica.Config();
        config["Username"] = "reeve-user";
        config["Password"] = "wrong-secret";
        var harness = await PluginHarness.StartAsync(config, connection);

        var health = harness.Plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Contain("broker.local:1883 refuses the login").And.NotContainAny("reeve-user", "wrong-secret");
    }

    [Theory]
    [InlineData("true", "does not accept MQTT 5. Turn \"Use MQTT 5\" off.")]
    [InlineData("false", "does not accept MQTT 3.1.1. Turn \"Use MQTT 5\" on.")]
    public async Task A_broker_that_refuses_the_mqtt_version_is_named_with_the_setting_that_helps(string useMqtt5, string advice)
    {
        var connection = Substitute.For<IMqttConnection>();
        connection.ConnectRefusal.Returns(MqttConnectRefusal.ProtocolVersion);
        var config = LoneReplica.Config();
        config["UseMqtt5"] = useMqtt5;
        var harness = await PluginHarness.StartAsync(config, connection);

        harness.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.Degraded && health.Message!.Contains(advice));
    }

    [Fact]
    public async Task Subscriptions_the_broker_refuses_are_named_in_the_health()
    {
        var connection = Substitute.For<IMqttConnection>();
        connection.IsConnected.Returns(true);
        connection.RefusedSubscriptions.Returns(2);
        var harness = await PluginHarness.StartAsync(connection: connection);

        harness.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.Degraded && health.Message!.Contains("refuses 2 subscription(s)"));
    }

    private sealed class ConnectionThatFailsToClose : IMqttConnection
    {
        public bool IsConnected => true;

        public MqttConnectRefusal ConnectRefusal => MqttConnectRefusal.None;

        public int RefusedSubscriptions => 0;

        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task PublishAsync(MqttOutboundMessage message, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SubscribeAsync(MqttSubscription subscription, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UnsubscribeAsync(string topicFilter, CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.FromException(new IOException("socket already gone"));
    }

    private sealed class FailingLeaseOwnership : IPluginConnectionOwnership
    {
        private readonly TaskCompletionSource retrying = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int acquired;

        public bool IsMultiReplica => true;

        public Task Retrying => retrying.Task;

        public async Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref acquired) == 1) return new LeaseWithoutLossSignal(resourceId);
            retrying.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        }
    }

    private sealed class LeaseWithoutLossSignal(string resourceId) : IPluginConnectionLease
    {
        public string ResourceId => resourceId;

        public CancellationToken Lost => throw new InvalidOperationException("no loss signal");

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_lease_that_fails_to_release_after_it_was_lost_is_taken_again_at_once()
    {
        var ownership = new LostOnFirstProbeOwnership();
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), LoneReplica.Config(),
            LoneReplica.Host(Substitute.For<IDeviceEventSink>(), ownership: ownership))
        {
            OwnershipInterval = TimeSpan.FromHours(1),
            LeaseProbeInterval = TimeSpan.FromMilliseconds(10),
        };

        await plugin.StartAsync(default);
        await ownership.TakenAgain.WaitAsync(TimeSpan.FromSeconds(5));

        ownership.ReleaseFailures.Should().Be(1);
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_lone_replica_that_cannot_read_the_stored_channel_map_fails_to_start_and_does_not_connect()
    {
        var broker = Substitute.For<Reeve.Plugins.Shared.Mqtt.IMqttBroker>();
        var host = LoneReplica.Host(Substitute.For<IDeviceEventSink>(), new RecordingSettings { FailReads = true }, mqtt: broker);
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), LoneReplica.Config(), host);

        var start = () => plugin.StartAsync(default);

        (await start.Should().ThrowAsync<HaMqttDiscoveryPlugin.ChannelMapUnreadableException>())
            .Which.Message.Should().Be("The saved channel-number map could not be read: read failed");
        broker.DidNotReceive().Open(Arg.Any<Reeve.Plugins.Shared.Mqtt.MqttConnectionOptions>());
        plugin.Ingesting.Should().BeFalse();
    }

    private sealed class LostOnFirstProbeOwnership : IPluginConnectionOwnership
    {
        private readonly TaskCompletionSource takenAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int acquired;
        private int releaseFailures;

        public Task TakenAgain => takenAgain.Task;

        public int ReleaseFailures => Volatile.Read(ref releaseFailures);

        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        {
            var count = Interlocked.Increment(ref acquired);
            if (count == 2) takenAgain.TrySetResult();
            var first = count == 1;
            return Task.FromResult<IPluginConnectionLease?>(new Lease(resourceId, first ? () => Interlocked.Increment(ref releaseFailures) : null));
        }

        private sealed class Lease(string resourceId, Action? failRelease) : IPluginConnectionLease
        {
            public string ResourceId => resourceId;

            public CancellationToken Lost => CancellationToken.None;

            public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

            public ValueTask DisposeAsync()
            {
                if (failRelease is null) return ValueTask.CompletedTask;
                failRelease();
                return ValueTask.FromException(new InvalidOperationException("release failed"));
            }
        }
    }
}
