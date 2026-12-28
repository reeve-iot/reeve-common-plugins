using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Cast;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastSourceListTests
{
    [Fact]
    public async Task Descriptor_is_redeclared_with_both_apps_when_new_app_appears()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();

        var events = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(events);

        var plugin = new CastPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["MdnsEnabled"] = "false" },
            host) { DeviceAuthenticator = CastTestPki.Default.Authenticator() };

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("cast-test-uuid", "127.0.0.1", receiver.Port, "Living Room TV");

        await WaitUntilAsync(() => events.ReceivedCalls().Any(c =>
                c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceDiscoveredAsync)),
            TimeSpan.FromSeconds(8),
            "initial DeviceDiscoveredAsync");

        await receiver.SwitchAppToAsync("Netflix", "CA5E8412", transportId: "web-2");

        CapabilityAvailabilityDescriptor? matchingDescriptor = null;

        await WaitUntilAsync(() =>
            {
                var call = events.ReceivedCalls().FirstOrDefault(c =>
                    c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceCapabilitiesChangedAsync)
                    && c.GetArguments().OfType<CapabilityAvailabilityDescriptor>().Any(d =>
                    {
                        var sourceCapability = d.Capabilities
                            .FirstOrDefault(cap => cap.Key == "mediaplayer.source");
                        return sourceCapability?.AllowedTokens != null
                               && sourceCapability.AllowedTokens.Contains("YouTube")
                               && sourceCapability.AllowedTokens.Contains("Netflix");
                    }));

                if (call is null) return false;

                matchingDescriptor = call.GetArguments()
                    .OfType<CapabilityAvailabilityDescriptor>()
                    .First(d => d.Capabilities
                        .FirstOrDefault(cap => cap.Key == "mediaplayer.source")
                        ?.AllowedTokens?.Contains("Netflix") == true);
                return true;
            },
            TimeSpan.FromSeconds(8),
            "DeviceCapabilitiesChangedAsync with {YouTube, Netflix} in mediaplayer.source");

        matchingDescriptor.Should().NotBeNull();

        var keys = matchingDescriptor!.Capabilities.Select(c => c.Key).ToList();

        keys.Should().Contain("mediaplayer.state",  because: "state must survive re-declaration");
        keys.Should().Contain("mediaplayer.volume",  because: "volume must survive re-declaration");
        keys.Should().Contain("mediaplayer.isMuted", because: "isMuted must survive re-declaration");
        keys.Should().Contain("mediaplayer.source",  because: "source is the primary changed capability");
        keys.Should().Contain("mediaplayer.command", because: "command must survive re-declaration");
        keys.Should().Contain("mediaplayer.mediaTitle",  because: "mediaTitle must survive re-declaration");
        keys.Should().Contain("mediaplayer.mediaArtist", because: "mediaArtist must survive re-declaration");
        keys.Should().Contain("mediaplayer.position",    because: "position must survive re-declaration");
        keys.Should().Contain("mediaplayer.duration",    because: "duration must survive re-declaration");

        var sourceEntry = matchingDescriptor.Capabilities.Single(c => c.Key == "mediaplayer.source");
        sourceEntry.Kind.Should().Be(CapabilityKind.OpenEnum);
        sourceEntry.AllowedTokens.Should().Contain("YouTube");
        sourceEntry.AllowedTokens.Should().Contain("Netflix");
        sourceEntry.Controllable.Should().BeTrue();

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Descriptor_is_not_redeclared_on_duplicate_receiver_status()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();

        var events = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(events);

        var plugin = new CastPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["MdnsEnabled"] = "false" },
            host) { DeviceAuthenticator = CastTestPki.Default.Authenticator() };

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("cast-test-uuid-2", "127.0.0.1", receiver.Port, "Bedroom TV");

        await WaitUntilAsync(() => events.ReceivedCalls().Any(c =>
                c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceDiscoveredAsync)),
            TimeSpan.FromSeconds(8),
            "initial DeviceDiscoveredAsync");

        var stateCallsBefore = events.ReceivedCalls()
            .Count(c => c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync));

        await receiver.SwitchAppToAsync("YouTube", "233637DE", transportId: "web-1");

        await WaitUntilAsync(() =>
                events.ReceivedCalls()
                    .Count(c => c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync))
                    > stateCallsBefore,
            TimeSpan.FromSeconds(4),
            "new DeviceStateChangedAsync after duplicate RECEIVER_STATUS");

        events.ReceivedCalls()
            .Any(c => c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceCapabilitiesChangedAsync))
            .Should().BeFalse("a duplicate RECEIVER_STATUS must not trigger a descriptor re-declaration");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Redeclared_descriptor_exposes_exactly_the_same_capability_set_as_initial_discovery()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();

        var events = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(events);

        var plugin = new CastPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { ["MdnsEnabled"] = "false" },
            host) { DeviceAuthenticator = CastTestPki.Default.Authenticator() };

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("cast-parity-uuid", "127.0.0.1", receiver.Port, "Parity TV");

        await WaitUntilAsync(() => events.ReceivedCalls().Any(c =>
                c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceDiscoveredAsync)),
            TimeSpan.FromSeconds(8),
            "initial DeviceDiscoveredAsync");

        await receiver.SwitchAppToAsync("Disney+", "C3B9E8F1", transportId: "web-3");

        await WaitUntilAsync(() => events.ReceivedCalls().Any(c =>
                c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceCapabilitiesChangedAsync)),
            TimeSpan.FromSeconds(8),
            "DeviceCapabilitiesChangedAsync after new app");

        var redeclaredDescriptor = events.ReceivedCalls()
            .First(c => c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceCapabilitiesChangedAsync))
            .GetArguments()
            .OfType<CapabilityAvailabilityDescriptor>()
            .First();

        var keys = redeclaredDescriptor.Capabilities.Select(c => c.Key).ToList();
        keys.Should().HaveCount(9, because: "Cast exposes exactly 9 media-player capabilities");

        keys.Should().Contain("mediaplayer.state",       because: "state must be declared");
        keys.Should().Contain("mediaplayer.volume",       because: "volume must be declared");
        keys.Should().Contain("mediaplayer.isMuted",      because: "isMuted must be declared");
        keys.Should().Contain("mediaplayer.source",       because: "source must be declared");
        keys.Should().Contain("mediaplayer.command",      because: "command must be declared");
        keys.Should().Contain("mediaplayer.mediaTitle",   because: "mediaTitle must be declared");
        keys.Should().Contain("mediaplayer.mediaArtist",  because: "mediaArtist must be declared");
        keys.Should().Contain("mediaplayer.position",     because: "position must be declared");
        keys.Should().Contain("mediaplayer.duration",     because: "duration must be declared");

        keys.Should().NotContain("mediaplayer.soundMode",
            because: "Cast has no soundMode capability");

        CapabilityAvailability Cap(string key) => redeclaredDescriptor.Capabilities.Single(c => c.Key == key);
        Cap("mediaplayer.state").Controllable.Should().BeFalse(      because: "state is read-only");
        Cap("mediaplayer.volume").Controllable.Should().BeTrue(       because: "volume is writable");
        Cap("mediaplayer.isMuted").Controllable.Should().BeTrue(      because: "isMuted is writable");
        Cap("mediaplayer.source").Controllable.Should().BeTrue(       because: "source is writable");
        Cap("mediaplayer.command").Controllable.Should().BeTrue(      because: "command is writable");
        Cap("mediaplayer.mediaTitle").Controllable.Should().BeFalse(  because: "mediaTitle is read-only");
        Cap("mediaplayer.mediaArtist").Controllable.Should().BeFalse( because: "mediaArtist is read-only");
        Cap("mediaplayer.position").Controllable.Should().BeTrue(     because: "position is seekable");
        Cap("mediaplayer.duration").Controllable.Should().BeFalse(    because: "duration is read-only");

        await plugin.StopAsync(default);
    }

    private static async Task WaitUntilAsync(Func<bool> cond, TimeSpan timeout, string? description = null)
    {
        var until = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < until)
        {
            if (cond()) return;
            await Task.Delay(50);
        }

        var label = description is { Length: > 0 } d
            ? $"Timed out waiting for: {d}"
            : $"Condition not met within {timeout.TotalSeconds}s.";
        throw new TimeoutException(label);
    }
}
