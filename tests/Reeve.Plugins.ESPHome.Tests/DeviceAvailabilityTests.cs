using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class DeviceAvailabilityTests
{
    private const string Node = "00:11:22:33:44:55";
    private static readonly string[] Devices = [$"{Node}/#switches", $"{Node}/temp1", $"{Node}/thermostat1"];

    private static (ESPHomePlugin Plugin, IPluginHostServices Host, DeviceEventLog Emitted) NewPlugin()
    {
        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "false" } }, hostServices);
        return (plugin, hostServices, DeviceEventLog.AttachTo(hostServices));
    }

    private static string[] ReportedUnavailable(IPluginHostServices host) =>
        host.DeviceEvents.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceAvailabilityChangedAsync)
                && call.GetArguments()[1] is false)
            .Select(call => (string)call.GetArguments()[0]!)
            .ToArray();

    [Fact]
    public async Task A_node_whose_connection_drops_has_every_device_reported_unavailable()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var (plugin, host, emitted) = NewPlugin();
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await emitted.WaitForStateAsync($"{Node}/thermostat1");

        server.DropConnections();
        await TestWaits.WaitUntilAsync(() => ReportedUnavailable(host).Length >= 3, "the dropped node's devices to be reported unavailable");

        ReportedUnavailable(host).Should().BeEquivalentTo($"{Node}/#switches", $"{Node}/temp1", $"{Node}/thermostat1");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_reconnect_reports_every_device_available_again_after_it_was_reported_unavailable()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var (plugin, host, _) = NewPlugin();
        var events = AvailabilityTimeline.AttachTo(host);
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(() => events.LastOnline(Devices).All(online => online), "the first state of every device");

        server.DropConnections();
        await TestWaits.WaitUntilAsync(() => ReportedUnavailable(host).Length >= Devices.Length, "the dropped node's devices to be reported unavailable");
        await TestWaits.WaitUntilAsync(() => events.LastOnline(Devices).All(online => online), "every device to be available again after the reconnect");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_report_still_running_when_the_node_reconnects_stops_and_lands_before_the_fresh_states()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var (plugin, host, _) = NewPlugin();
        var events = AvailabilityTimeline.AttachTo(host);
        var firstReport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = 0;
        host.DeviceEvents.DeviceAvailabilityChangedAsync(Arg.Any<string>(), false, Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref reports) == 1 ? firstReport.Task : Task.CompletedTask);
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(() => events.LastOnline(Devices).All(online => online), "the first state of every device");

        server.DropConnections();
        await TestWaits.WaitUntilAsync(() => server.ReceivedMessages.OfType<ListEntitiesRequest>().Count() >= 2, "the node to be listed again after the reconnect");
        firstReport.SetResult();
        await TestWaits.WaitUntilAsync(() => events.LastOnline(Devices).All(online => online), "every device to be available again after the reconnect");

        ReportedUnavailable(host).Should().HaveCount(1, "the report stops once the node has a new connection");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_deep_sleep_node_that_disconnects_reports_nothing_unavailable()
    {
        await using var server = new MockESPHomeServer(deepSleep: true);
        server.Start();
        var (plugin, host, emitted) = NewPlugin();
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await emitted.WaitForStateAsync($"{Node}/thermostat1");
        var statesBeforeSleep = emitted.States.Count;

        server.DropConnections();
        await TestWaits.WaitUntilAsync(() => emitted.States.Count >= statesBeforeSleep + Devices.Length, "the states the node sends when it wakes again");

        ReportedUnavailable(host).Should().BeEmpty("a node that sleeps between wake-ups is not offline while it sleeps");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Giving_up_the_connection_on_lease_loss_or_stop_reports_nothing_unavailable()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var (plugin, host, emitted) = NewPlugin();
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await emitted.WaitForStateAsync($"{Node}/thermostat1");

        await plugin.EvictFencedConnectionAsync(Node, new ESPHomePlugin.NodeEndpoint("127.0.0.1", server.Port, null));
        await plugin.StopAsync(default);

        ReportedUnavailable(host).Should().BeEmpty();
    }
}

internal sealed class AvailabilityTimeline
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string SourceId, bool Online)> events = new();

    public static AvailabilityTimeline AttachTo(IPluginHostServices host)
    {
        var timeline = new AvailabilityTimeline();
        host.DeviceEvents
            .When(e => e.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => timeline.events.Enqueue((call.ArgAt<string>(0), call.ArgAt<CanonicalDevice>(1).Online)));
        host.DeviceEvents
            .When(e => e.DeviceAvailabilityChangedAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()))
            .Do(call => timeline.events.Enqueue((call.ArgAt<string>(0), call.ArgAt<bool>(1))));
        return timeline;
    }

    public IEnumerable<bool> LastOnline(IEnumerable<string> sourceIds)
    {
        var snapshot = events.ToArray();
        return sourceIds.Select(id => snapshot.LastOrDefault(e => e.SourceId == id) is { SourceId: not null } last && last.Online);
    }
}
