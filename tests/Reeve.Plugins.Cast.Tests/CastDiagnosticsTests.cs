using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Cast;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastDiagnosticsTests
{
    [Fact]
    public async Task CollectAsync_reports_connected_device_state_and_app()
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

        await WaitUntilAsync(async () =>
        {
            var snap = await plugin.CollectAsync(default);
            if (snap["devices"] is not Dictionary<string, object?> devs) return false;
            if (!devs.TryGetValue("cast-uuid", out var raw)) return false;
            if (raw is not Dictionary<string, object?> dev) return false;
            return dev.TryGetValue("state", out var st) && (string?)st == "playing";
        },
        TimeSpan.FromSeconds(10),
        "state == playing after full RECEIVER_STATUS + MEDIA_STATUS ingest");

        var diag = await plugin.CollectAsync(default);

        ((int)diag["discoveredDeviceCount"]!).Should().Be(1,
            "one device was registered via ConnectToDeviceAsync");

        var connectedIds = (string[])diag["connectedDeviceIds"]!;
        connectedIds.Should().Contain("cast-uuid",
            "the connected device's sourceId must appear in connectedDeviceIds");

        var devices = (Dictionary<string, object?>)diag["devices"]!;
        devices.Should().ContainKey("cast-uuid");

        var device = (Dictionary<string, object?>)devices["cast-uuid"]!;

        ((bool)device["connected"]!).Should().BeTrue(
            "the device is still connected after the full status exchange");

        ((string?)device["state"]).Should().Be("playing",
            "PLAYING playerState maps to canonical state 'playing'");

        ((string?)device["activeApp"]).Should().Be("YouTube",
            "the receiver's running displayName 'YouTube' is the active app");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task CollectAsync_on_empty_plugin_reports_zero_devices()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.Logger.Returns(NullLogger.Instance);

        var plugin = new CastPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["MdnsEnabled"] = "false" },
            host) { DeviceAuthenticator = CastTestPki.Default.Authenticator() };

        await plugin.StartAsync(default);

        var diag = await plugin.CollectAsync(default);

        ((int)diag["discoveredDeviceCount"]!).Should().Be(0,
            "no devices were connected so discoveredDeviceCount must be 0");

        var connectedIds = (string[])diag["connectedDeviceIds"]!;
        connectedIds.Should().BeEmpty(
            "no devices were connected so connectedDeviceIds must be empty");

        var devices = (Dictionary<string, object?>)diag["devices"]!;
        devices.Should().BeEmpty(
            "the per-device map must be empty when no connections exist");

        await plugin.StopAsync(default);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string? description = null)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        var label = description is { Length: > 0 } d
            ? $"Timed out waiting for: {d}"
            : $"Condition not met within {timeout.TotalSeconds}s.";
        throw new TimeoutException(label);
    }
}
