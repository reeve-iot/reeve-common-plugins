using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Cast;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastPluginTests
{
    [Fact]
    public async Task Connects_ingests_playing_state_and_round_trips_a_volume_command()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();

        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.Logger.Returns(NullLogger.Instance);
        var events = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(events);

        var plugin = new CastPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["MdnsEnabled"] = "false" },
            host) { DeviceAuthenticator = CastTestPki.Default.Authenticator() };

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("cast-uuid", "127.0.0.1", receiver.Port, "Living Room TV");

        await WaitUntilAsync(() => events.ReceivedCalls().Any(c =>
            c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync)
            && c.GetArguments().OfType<CanonicalDevice>().Any(d => d is MediaPlayerDevice { State: "playing" })),
            TimeSpan.FromSeconds(8),
            "playing-state ingest");

        await plugin.SendDeviceCommandAsync(
            "cast-uuid",
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", 80)),
            default);

        await WaitUntilAsync(
            () => receiver.LastSetVolumeLevel is { } l && Math.Abs(l - 0.8) < 1e-9,
            TimeSpan.FromSeconds(8),
            "SET_VOLUME 0.8 reaching mock");

        await WaitUntilAsync(() => events.ReceivedCalls().Any(c =>
            c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync)
            && c.GetArguments().OfType<CanonicalDevice>().Any(d => d is MediaPlayerDevice { Volume: 80 })),
            TimeSpan.FromSeconds(8),
            "canonical Volume == 80 after SET_VOLUME echo");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Media_transport_command_carries_the_active_mediaSessionId()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();

        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(Substitute.For<IDeviceEventSink>());

        var plugin = new CastPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["MdnsEnabled"] = "false" },
            host) { DeviceAuthenticator = CastTestPki.Default.Authenticator() };

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("cast-uuid", "127.0.0.1", receiver.Port, "Living Room TV");

        await WaitUntilAsync(() => host.DeviceEvents.ReceivedCalls().Any(c =>
            c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync)
            && c.GetArguments().OfType<CanonicalDevice>().Any(d => d is MediaPlayerDevice { State: "playing" })),
            TimeSpan.FromSeconds(8),
            "playing-state ingest (media session established)");

        await plugin.SendDeviceCommandAsync(
            "cast-uuid",
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", "play")),
            default);

        await WaitUntilAsync(
            () => receiver.ReceivedMessages.Any(m => m.Namespace == CastNamespaces.Media && TypeOf(m.PayloadUtf8) == "PLAY"),
            TimeSpan.FromSeconds(8),
            "media PLAY reaching mock");

        var play = receiver.ReceivedMessages.First(m => m.Namespace == CastNamespaces.Media && TypeOf(m.PayloadUtf8) == "PLAY");
        var root = JsonElement.Parse(play.PayloadUtf8);
        root.TryGetProperty("mediaSessionId", out var sid).Should().BeTrue(
            "real Cast receivers reject media session commands that omit mediaSessionId");
        sid.GetInt32().Should().Be(1, "the active media session id from MEDIA_STATUS");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Heartbeat_detected_death_marks_the_device_unavailable()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();

        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.Logger.Returns(NullLogger.Instance);
        var events = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(events);

        var plugin = new CastPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["MdnsEnabled"] = "false", ["HeartbeatSeconds"] = "1" },
            host) { DeviceAuthenticator = CastTestPki.Default.Authenticator() };

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("cast-uuid", "127.0.0.1", receiver.Port, "Living Room TV");

        await WaitUntilAsync(
            () => events.ReceivedCalls().Any(c =>
                c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceAvailabilityChangedAsync)
                && c.GetArguments() is { } a && a.Length >= 2 && (string?)a[0] == "cast-uuid" && a[1] is true),
            TimeSpan.FromSeconds(8),
            "initial availability=true");

        receiver.StopResponding();

        await WaitUntilAsync(
            () => events.ReceivedCalls().Any(c =>
                c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceAvailabilityChangedAsync)
                && c.GetArguments() is { } a && a.Length >= 2 && (string?)a[0] == "cast-uuid" && a[1] is false),
            TimeSpan.FromSeconds(12),
            "availability=false after heartbeat-detected death");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Command_throws_when_device_not_connected_and_the_host_has_no_ownership_facade()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(Substitute.For<IDeviceEventSink>());
        host.TryGet<Reeve.PluginAbstractions.Cluster.IPluginConnectionOwnership>()
            .Returns((Reeve.PluginAbstractions.Cluster.IPluginConnectionOwnership?)null);

        var plugin = new CastPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["MdnsEnabled"] = "false" },
            host) { DeviceAuthenticator = CastTestPki.Default.Authenticator() };

        await plugin.StartAsync(default);

        var act = async () => await plugin.SendDeviceCommandAsync(
            "absent",
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", "play")),
            default);

        await act.Should().ThrowAsync<InvalidOperationException>();

        await plugin.StopAsync(default);
    }

    private static string? TypeOf(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private static async Task WaitUntilAsync(Func<bool> cond, TimeSpan timeout, string? description = null)
    {
        var until = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < until)
        {
            if (cond()) return;
            await Task.Delay(50);
        }
        var label = description is { Length: > 0 } d ? $"Timed out waiting for: {d}" : $"Condition not met within {timeout.TotalSeconds}s.";
        throw new TimeoutException(label);
    }
}
