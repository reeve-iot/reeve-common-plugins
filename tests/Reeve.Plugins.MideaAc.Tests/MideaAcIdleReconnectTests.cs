using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions.Devices;
using Reeve.Plugins.MideaAc.Canonical;
using Reeve.Plugins.MideaAc.Protocol;
using Reeve.Plugins.MideaAc.Tests.Protocol;

namespace Reeve.Plugins.MideaAc.Tests;

public class MideaAcIdleReconnectTests
{
    private const string DeviceIdText = "123456789012345";
    private const ulong DeviceId = 123456789012345;

    private const string TokenHex =
        "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff" +
        "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    private const string KeyHex = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";

    private static string CapabilitiesReplyFrameHex =>
        GoldenVectors.PlaintextFrames.First(v => v.Hex.Contains("b507", StringComparison.OrdinalIgnoreCase)).Hex;

    private static string StateReplyFrameHex =>
        GoldenVectors.PlaintextFrames.First(v => v.Hex.Contains("c00146", StringComparison.OrdinalIgnoreCase)).Hex;

    [Fact]
    public async Task A_device_that_closes_the_idle_connection_is_reconnected_without_a_failure()
    {
        var opened = 0;
        using var harness = NewHarness(() =>
        {
            opened++;
            return ScriptedDevice(dieAfterPolls: opened == 1 ? 1 : int.MaxValue);
        });

        harness.Plugin.FollowerRetryInterval = TimeSpan.FromMilliseconds(50);
        await harness.Plugin.StartAsync(CancellationToken.None);

        await WaitForAsync(() => opened >= 2, TimeSpan.FromSeconds(10));

        opened.Should().BeGreaterThanOrEqualTo(2, "the closed connection must be rebuilt");
        harness.Plugin.GetHealth().Status.Should().NotBe(PluginHealthStatus.Degraded,
            "an idle close is the device's normal behaviour, not a degraded plugin");

        await harness.Plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_second_failure_after_reconnecting_is_treated_as_a_real_failure()
    {
        var opened = 0;
        using var harness = NewHarness(() =>
        {
            opened++;
            return ScriptedDevice(dieAfterPolls: opened == 1 ? 1 : 0);
        });

        harness.Plugin.FollowerRetryInterval = TimeSpan.FromMilliseconds(50);
        await harness.Plugin.StartAsync(CancellationToken.None);

        await WaitForAsync(() => opened >= 3, TimeSpan.FromSeconds(10));
        opened.Should().BeGreaterThanOrEqualTo(3, "the backoff path keeps trying");

        _ = harness.Lease.Received().DisposeAsync();

        await harness.Plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task An_idle_reconnect_keeps_the_lease_so_no_peer_starts_polling_too()
    {
        var opened = 0;
        using var harness = NewHarness(() =>
        {
            opened++;
            return ScriptedDevice(dieAfterPolls: 1);
        });

        harness.Plugin.FollowerRetryInterval = TimeSpan.FromMilliseconds(50);
        await harness.Plugin.StartAsync(CancellationToken.None);

        await WaitForAsync(() => opened >= 3, TimeSpan.FromSeconds(10));

        _ = harness.Lease.DidNotReceive().DisposeAsync();
        harness.Plugin.GetHealth().Status.Should().NotBe(PluginHealthStatus.Degraded);
        ReportedUnavailable(harness).Should().BeFalse("an idle close the plugin recovers from is not an outage");

        await harness.Plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_device_that_stops_answering_is_reported_unavailable()
    {
        var opened = 0;
        using var harness = NewHarness(() =>
        {
            opened++;
            return ScriptedDevice(dieAfterPolls: opened == 1 ? 1 : 0);
        });

        harness.Plugin.FollowerRetryInterval = TimeSpan.FromMilliseconds(50);
        await harness.Plugin.StartAsync(CancellationToken.None);

        await WaitForAsync(() => ReportedUnavailable(harness), TimeSpan.FromSeconds(10));

        ReportedUnavailable(harness).Should().BeTrue("a dead unit must not keep showing its last reading as live");

        await harness.Plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Losing_the_lease_reports_nothing_unavailable()
    {
        var opened = 0;
        using var harness = NewHarness(() =>
        {
            opened++;
            return ScriptedDevice(dieAfterPolls: int.MaxValue);
        });
        harness.Lease.IsStillOwnedAsync(Arg.Any<CancellationToken>()).Returns(true, false);

        harness.Plugin.FollowerRetryInterval = TimeSpan.FromSeconds(30);
        await harness.Plugin.StartAsync(CancellationToken.None);

        await WaitForAsync(() => harness.Lease.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(IPluginConnectionLease.DisposeAsync)),
            TimeSpan.FromSeconds(10));
        await harness.Plugin.StopAsync(CancellationToken.None);

        _ = harness.Lease.Received().DisposeAsync();
        ReportedUnavailable(harness).Should().BeFalse("the peer that takes the lease publishes the state");
    }

    [Fact]
    public async Task A_command_while_the_connection_is_down_is_refused_and_opens_no_second_connection()
    {
        var opened = 0;
        var insideCommand = new AsyncLocal<bool>();
        var openedByCommand = 0;
        using var harness = NewHarness(() =>
        {
            if (insideCommand.Value) Interlocked.Increment(ref openedByCommand);
            return Interlocked.Increment(ref opened) == 1 ? ScriptedDevice(dieAfterPolls: 1) : UnreachableDevice();
        }, clustered: false);

        await harness.Plugin.StartAsync(CancellationToken.None);
        await WaitForAsync(() => ReportedUnavailable(harness) && !harness.Plugin.IsLeader, TimeSpan.FromSeconds(10));

        insideCommand.Value = true;
        var act = async () => await harness.Plugin.SendDeviceCommandAsync(harness.Plugin.SourceId,
            DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Number(MideaCanonicalKeys.TargetTemperature, 23)),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        insideCommand.Value = false;
        openedByCommand.Should().Be(0, "a command never opens a connection the poll loop does not own, so no socket is orphaned");

        await harness.Plugin.StopAsync(CancellationToken.None);
    }

    private static bool ReportedUnavailable(Harness harness) =>
        harness.Events.ReceivedCalls().Any(call =>
            call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceAvailabilityChangedAsync) && call.GetArguments()[1] is false);

    [Fact]
    public async Task A_command_arriving_on_an_idle_closed_socket_still_reaches_the_device()
    {
        var opened = 0;
        using var harness = NewHarness(
            () =>
            {
                opened++;
                return ScriptedDevice(dieAfterPolls: 1);
            },
            pollInterval: TimeSpan.FromSeconds(30));

        await harness.Plugin.StartAsync(CancellationToken.None);

        await WaitForAsync(
            () => harness.Events.ReceivedCalls().Any(call => call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync)),
            TimeSpan.FromSeconds(10));

        var command = new DeviceCommand(DeviceType.Climate,
        [
            DeviceCommandValue.Number(MideaCanonicalKeys.TargetTemperature, 23),
        ]);

        var act = async () => await harness.Plugin
            .SendDeviceCommandAsync(harness.Plugin.SourceId, command, CancellationToken.None);

        await act.Should().NotThrowAsync("the command must rebuild the socket instead of failing on it");
        opened.Should().BeGreaterThanOrEqualTo(2, "the command path has to reconnect, not just the poll");
        _ = harness.Lease.DidNotReceive().DisposeAsync();

        await harness.Plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Reconnecting_does_not_re_announce_the_device_when_its_capabilities_are_unchanged()
    {
        var opened = 0;
        using var harness = NewHarness(() =>
        {
            opened++;
            return ScriptedDevice(dieAfterPolls: 1);
        });

        harness.Plugin.FollowerRetryInterval = TimeSpan.FromMilliseconds(50);
        await harness.Plugin.StartAsync(CancellationToken.None);

        await WaitForAsync(() => opened >= 4, TimeSpan.FromSeconds(10));

        await harness.Events.Received(1).DeviceDiscoveredAsync(
            Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>());

        await harness.Plugin.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void The_default_device_name_is_AC_plus_an_instance_discriminator()
    {
        var a = Guid.Parse("8bb363eb-86d4-4179-8560-f6a832b2e431");
        var b = Guid.Parse("11111111-2222-4333-8444-555555555555");

        var first = MideaAcConfig.Parse(new Dictionary<string, string> { ["DeviceIp"] = "192.0.2.33" }, null, a);
        var second = MideaAcConfig.Parse(new Dictionary<string, string> { ["DeviceIp"] = "192.0.2.34" }, null, b);

        first.FriendlyName.Should().Be("AC - 8bb363eb");
        second.FriendlyName.Should().Be("AC - 11111111");
        first.FriendlyName.Should().NotBe(second.FriendlyName,
            "two instances must not publish the same device name");
    }

    [Fact]
    public void The_configuration_schema_is_written_in_english()
    {
        var polish = "ąćęłńóśźżĄĆĘŁŃÓŚŹŻ".ToCharArray();

        foreach (var field in new MideaAcPluginFactory().ConfigurationSchema)
        {
            var text = $"{field.Label} {field.Description} {field.DefaultValue}";
            text.Should().NotContainAny(polish.Select(c => c.ToString()),
                "field '{0}' must be readable to every operator, not only a Polish-speaking one", field.Name);
        }
    }

    private sealed record Harness(
        MideaAcPlugin Plugin,
        IPluginConnectionLease Lease,
        IDeviceEventSink Events) : IDisposable
    {
        public void Dispose() => Plugin.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }
    }

    private static FakeMideaTransport UnreachableDevice() =>
        new() { EndStreamWhenDrained = true, OnWrite = _ => [] };

    private static FakeMideaTransport ScriptedDevice(int dieAfterPolls)
    {
        var key = Convert.FromHexString(KeyHex);
        var plain = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var session = FakeMideaDevice.SessionKeyFor(key, plain);

        var transport = new FakeMideaTransport { EndStreamWhenDrained = false };
        var handshakeDone = false;
        var requests = 0;

        transport.OnWrite = _ =>
        {
            if (!handshakeDone)
            {
                handshakeDone = true;
                return [FakeMideaDevice.HandshakeReply(key, plain)];
            }

            if (transport.Writes.Count == 2)
            {
                return [FakeMideaDevice.Reply(session, DeviceId, Convert.FromHexString(CapabilitiesReplyFrameHex))];
            }

            requests++;
            if (requests > dieAfterPolls)
            {
                transport.EndStreamWhenDrained = true;
                return [];
            }

            return [FakeMideaDevice.Reply(session, DeviceId, Convert.FromHexString(StateReplyFrameHex))];
        };

        return transport;
    }

    private static Harness NewHarness(Func<IMideaTransport> transportFactory, TimeSpan? pollInterval = null, bool clustered = true)
    {
        var events = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(events);

        var lease = Substitute.For<IPluginConnectionLease>();
        lease.IsStillOwnedAsync(Arg.Any<CancellationToken>()).Returns(true);
        var ownership = Substitute.For<IPluginConnectionOwnership>();
        ownership.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(lease);
        host.TryGet<IPluginConnectionOwnership>().Returns(clustered ? ownership : null);

        var config = new Dictionary<string, string>
        {
            ["DeviceIp"] = "192.0.2.33",
            ["DeviceId"] = DeviceIdText,
            ["Token"] = TokenHex,
            ["Key"] = KeyHex,
            ["PollIntervalSeconds"] = "30",
        };

        var plugin = new MideaAcPlugin(Guid.NewGuid(), config, host)
        {
            TransportFactory = _ => transportFactory(),
            HandshakeSettleDelay = TimeSpan.Zero,
            PollIntervalOverride = pollInterval ?? TimeSpan.FromMilliseconds(60),
        };

        return new Harness(plugin, lease, events);
    }
}
