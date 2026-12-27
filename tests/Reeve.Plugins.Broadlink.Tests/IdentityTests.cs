using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.Broadlink.Canonical;
using Reeve.Plugins.Broadlink.Protocol;
using Reeve.Plugins.Broadlink.Simulator;

namespace Reeve.Plugins.Broadlink.Tests;

public sealed class IdentityTests
{
    private const string FirstPlug = "broadlink-34ea34000001";
    private const string OtherPlug = "broadlink-34ea340000ee";

    private static void PollRarely(BroadlinkPlugin plugin) => plugin.PollIntervalOverride = TimeSpan.FromHours(1);

    [Fact]
    public async Task A_plug_that_took_over_the_address_is_not_switched_by_a_command_for_the_first_one()
    {
        await using var rig = await (await Rig.StartAsync("sp2", configure: PollRarely)).ConnectedAsync();
        var other = new PlugBehaviour(PlugGeneration.Plain) { On = true };
        await rig.ReplaceDeviceAsync(0xee, other);

        var act = () => rig.Plugin.SendDeviceCommandAsync(
            FirstPlug,
            Reeve.Contracts.Devices.Canonical.DeviceCommand.Single(
                Reeve.Contracts.Devices.Canonical.DeviceType.Outlet,
                Reeve.Contracts.Devices.Canonical.DeviceCommandValue.Toggle("outlet.channels[1].isOn", false)),
            CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*different Broadlink device*");
        other.Switched.Should().BeEmpty();
    }

    [Fact]
    public async Task A_remote_that_took_over_the_address_does_not_transmit_a_code_for_the_first_one()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini", configure: PollRarely)).ConnectedAsync();
        var sourceId = rig.SourceId;
        var other = new RemoteBehaviour(true, RemoteSensors.TemperatureAndHumidityHundredths, false);
        await rig.ReplaceDeviceAsync(0xee, other);

        var act = () => rig.Plugin.SendDeviceCommandAsync(
            sourceId, BroadlinkKeys.SendCode, """{"broadlink.send_code":"JgAMAAABKJMTEhM3EwANBQ=="}""", CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*different Broadlink device*");
        other.Transmitted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_that_took_over_the_address_is_published_as_itself_and_the_first_one_goes_offline()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();
        await rig.ReplaceDeviceAsync(0xee, new PlugBehaviour(PlugGeneration.Plain) { On = false });

        await Wait.Until(() => rig.Events.CanonicalStateChanges.Last().DeviceSourceId == OtherPlug, "the other plug is published");

        rig.Events.CanonicalStateChanges.Where(c => c.DeviceSourceId == FirstPlug)
            .Should().OnlyContain(c => ((Reeve.Contracts.Devices.Canonical.OutletDevice)c.State).Channels[0].IsOn);
        rig.Events.AvailabilityChanges.Last(c => c.DeviceSourceId == FirstPlug).Online.Should().BeFalse();
        await Wait.Until(
            () => rig.Events.AvailabilityChanges.Last() == new DeviceAvailabilityChange(OtherPlug, true), "the other plug is online");
    }

    [Fact]
    public async Task A_device_that_is_off_when_the_plugin_restarts_is_marked_offline()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();
        await rig.Plugin.StopAsync(CancellationToken.None);
        rig.Events.AvailabilityChanges.Should().NotContain(c => !c.Online);
        rig.Simulated.Silent = true;
        await using var restarted = Rig.NewPlugin(rig.Simulated, rig.Host);
        restarted.RequestTimeout = TimeSpan.FromMilliseconds(100);

        await restarted.StartAsync(CancellationToken.None);

        await Wait.Until(
            () => rig.Events.AvailabilityChanges.Last() == new DeviceAvailabilityChange(FirstPlug, false), "the plug is marked offline");
    }

    [Fact]
    public async Task A_device_replaced_while_the_plugin_was_stopped_goes_offline()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();
        await rig.Plugin.StopAsync(CancellationToken.None);
        await rig.ReplaceDeviceAsync(0xee, new PlugBehaviour(PlugGeneration.Plain));
        await using var restarted = Rig.NewPlugin(rig.Simulated, rig.Host);

        await restarted.StartAsync(CancellationToken.None);

        await Wait.Until(
            () => rig.Events.AvailabilityChanges.Contains(new DeviceAvailabilityChange(FirstPlug, false)), "the first plug is marked offline");
    }

    [Fact]
    public async Task An_unsupported_model_is_logged_as_a_refusal_and_not_as_an_unexpected_failure()
    {
        await using var simulated = Rig.Simulate("lb1");
        var logger = new LevelLogger();
        using var host = new FakePluginHostServices(logger);
        await using var plugin = Rig.NewPlugin(simulated, host);

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => logger.Has(LogLevel.Warning), "the refusal is logged");

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
        logger.Has(LogLevel.Error).Should().BeFalse();
    }

    [Fact]
    public async Task An_address_the_system_refuses_to_send_to_is_named_as_a_likely_broadcast_address()
    {
        await using var simulated = Rig.Simulate("sp2");
        using var host = Rig.NewHost();
        await using var plugin = Rig.NewPlugin(simulated, host);
        plugin.TransportFactory = _ => new ForbiddenTransport();

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the refusal is reported");

        plugin.GetHealth().Message.Should().Contain("broadcast address");
    }

    private sealed class ForbiddenTransport : IBroadlinkTransport
    {
        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken) =>
            ValueTask.FromException(new SocketException((int)SocketError.AccessDenied));

        public ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken) =>
            ValueTask.FromException<byte[]>(new SocketException((int)SocketError.AccessDenied));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class LevelLogger : ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<LogLevel, bool> seen = new();

        public bool Has(LogLevel level) => seen.ContainsKey(level);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            seen[logLevel] = true;
    }
}
