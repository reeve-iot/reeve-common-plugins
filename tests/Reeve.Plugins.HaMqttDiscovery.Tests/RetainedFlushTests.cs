using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class RetainedFlushTests
{
    private static string Switch(string id) => System.Text.Json.JsonSerializer.Serialize(new
    {
        unique_id = id, state_topic = $"relay/{id}/state", command_topic = $"relay/{id}/set",
        device = new { identifiers = new[] { "relay" }, name = "Relay" }
    });

    private static readonly string[] OnlyFirst = ["a"];

    private static readonly string[] Both = ["a", "b"];

    private static HashSet<string> Channels(TypedDiscoveredDevice device) =>
        ((DiscoveredSwitchDevice)device).Channels.Select(channel => channel.SourceId!).ToHashSet();

    private sealed record Rig(HaMqttDiscoveryPlugin Plugin, ManualTimeProvider Clock, DiscoveryRecorder Discovered, IMqttConnection Connection);

    private static Rig Build()
    {
        var clock = new ManualTimeProvider();
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var connection = Substitute.For<IMqttConnection>();
        connection.IsConnected.Returns(true);
        var broker = Substitute.For<IMqttBroker>();
        broker.Open(Arg.Any<MqttConnectionOptions>()).Returns(connection);
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<ISettingsStoreAccess>().Returns(new RecordingSettings());
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.TryGet<IMqttBroker>().Returns(broker);
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(),
            new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" }, host, clock);
        return new Rig(plugin, clock, discovered, connection);
    }

    [Fact]
    public Task A_config_that_arrives_while_its_device_is_being_flushed_is_published_with_that_flush() => Task.Run(async () =>
    {
        var rig = Build();
        var subscribing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Connection.SubscribeAsync(Arg.Is<MqttSubscription>(s => s.TopicFilter == "relay/a/state"), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                subscribing.TrySetResult();
                return release.Task;
            });
        await rig.Plugin.StartAsync(default);

        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: true, default);
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        await subscribing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Plugin.ProcessMessageAsync("homeassistant/switch/b/config", Switch("b"), retained: true, default);
        rig.Clock.NextDueAt.Should().BeNull("a config buffered during its device's flush waits for that flush, not for a new quiet period");
        release.SetResult();

        await rig.Discovered.WhenCountAsync(1);
        rig.Discovered.Devices.Should().ContainSingle().Which.Should().Match<TypedDiscoveredDevice>(device =>
            Channels(device).SetEquals(Both));
        rig.Plugin.RetainedConfigCount.Should().Be(0);
        await rig.Plugin.StopAsync(default);
    });

    [Fact]
    public Task A_config_that_arrives_while_its_device_is_published_is_flushed_again_in_the_same_pass() => Task.Run(async () =>
    {
        var clock = new ManualTimeProvider();
        var sink = Substitute.For<IDeviceEventSink>();
        var published = new List<TypedDiscoveredDevice>();
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            int count;
            lock (published)
            {
                published.Add((TypedDiscoveredDevice)call[0]);
                count = published.Count;
            }
            if (count > 1) return Task.CompletedTask;
            publishing.TrySetResult();
            return release.Task;
        });
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(),
            new Dictionary<string, string> { ["Host"] = "broker.local", ["RetainedConfigSettleSeconds"] = "2" },
            LoneReplica.Host(sink, new RecordingSettings()), clock);

        int PublishedCount()
        {
            lock (published) return published.Count;
        }

        await plugin.ProcessMessageAsync("homeassistant/switch/a/config", Switch("a"), retained: true, default);
        clock.Advance(TimeSpan.FromSeconds(2));
        await publishing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await plugin.ProcessMessageAsync("homeassistant/switch/b/config", Switch("b"), retained: true, default);
        release.SetResult();

        await LoneReplica.WaitAsync(() => plugin.RetainedConfigCount == 0 && PublishedCount() == 2);
        lock (published)
        {
            Channels(published[0]).Should().BeEquivalentTo(OnlyFirst);
            Channels(published[1]).Should().BeEquivalentTo(Both);
        }
        clock.NextDueAt.Should().BeNull();
    });
}
