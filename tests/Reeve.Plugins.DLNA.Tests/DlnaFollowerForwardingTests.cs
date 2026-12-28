using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public sealed class DlnaFollowerForwardingTests
{
    private const string Udn = "uuid:renderer-1";

    private static Dictionary<string, string> Config() => new()
    {
        ["DiscoveryMode"] = "StaticOnly",
        ["ScanIntervalMinutes"] = "5",
        ["PollIntervalSeconds"] = "10",
    };

    private static RendererDescription Desc(int port) => new(
        Udn, "Renderer",
        $"http://127.0.0.1:{port}/rootDesc.xml",
        $"http://127.0.0.1:{port}/AVTransport/control",
        $"http://127.0.0.1:{port}/RenderingControl/control");

    private static DeviceCommand Play() =>
        DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));

    private static DlnaPlugin NewPlugin(SharedOwnership.Replica replica, IHttpEgress? egress = null)
    {
        var host = new FakePluginHostServices()
            .With<IHttpEgress>(egress ?? new FakeHttpEgress())
            .With<IPluginConnectionOwnership>(replica);
        var plugin = new DlnaPlugin(Guid.NewGuid(), Config(), host) { LeaseRetryInterval = TimeSpan.FromMilliseconds(50) };
        replica.Plugin = plugin;
        return plugin;
    }

    private static async Task<(DlnaPlugin Follower, SharedOwnership.Replica Replica)> FollowerBesidePeerHolderAsync(
        SharedOwnership shared)
    {
        (await shared.ForReplica().TryAcquireAsync(Udn)).Should().NotBeNull();
        var replica = shared.ForReplica();
        var follower = NewPlugin(replica);
        await follower.StartAsync(default);
        return (follower, replica);
    }

    private static bool PlayReached(MockUpnpRenderer renderer) =>
        renderer.ReceivedActions.Any(a => a.Contains("#Play", StringComparison.Ordinal));

    [Fact]
    public async Task A_command_on_a_follower_runs_on_the_replica_that_holds_the_renderer()
    {
        await using var renderer = new MockUpnpRenderer { Udn = Udn };
        var shared = new SharedOwnership();
        var holder = NewPlugin(shared.ForReplica());
        await holder.StartAsync(default);
        await holder.ConnectToDeviceAsync(Desc(renderer.Port), volumeMax: 100);
        shared.IsHeld(Udn).Should().BeTrue("the holder took the renderer's lease");

        var follower = NewPlugin(shared.ForReplica());
        await follower.StartAsync(default);
        await follower.ConnectToDeviceAsync(Desc(renderer.Port), volumeMax: 100);

        await follower.SendDeviceCommandAsync(Udn, Play(), default);

        PlayReached(renderer).Should().BeTrue("the holder sent Play to the renderer");
        shared.HolderCalls.Should().Be(1, "the holder runs a forwarded command itself instead of forwarding it again");
        ((int)(await follower.CollectAsync(default))["discoveredRendererCount"]!).Should().Be(0, "a follower never connects");

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
        await holder.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_on_the_holder_runs_there_without_asking_for_the_holder()
    {
        await using var renderer = new MockUpnpRenderer { Udn = Udn };
        var shared = new SharedOwnership();
        var holder = NewPlugin(shared.ForReplica());
        await holder.StartAsync(default);
        await holder.ConnectToDeviceAsync(Desc(renderer.Port), volumeMax: 100);

        await holder.SendDeviceCommandAsync(Udn, Play(), default);

        PlayReached(renderer).Should().BeTrue();
        shared.HolderCalls.Should().Be(0);

        await holder.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Theory]
    [InlineData(PluginHolderUnavailableReason.NoHolder)]
    [InlineData(PluginHolderUnavailableReason.NotTaken)]
    [InlineData(PluginHolderUnavailableReason.HolderMoved)]
    public async Task A_command_no_holder_ran_fails_as_not_executed_and_is_sent_once(PluginHolderUnavailableReason reason)
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);
        shared.CarrierFailure = new PluginHolderUnavailableException(Udn, reason);

        var act = () => follower.SendDeviceCommandAsync(Udn, Play(), default);

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>())
            .WithMessage("*NOT executed*").WithInnerException<PluginHolderUnavailableException>();
        shared.HolderCalls.Should().Be(1);

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_the_holder_may_have_run_times_out_and_is_not_sent_again()
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);
        shared.CarrierFailure = new PluginHolderCallUnconfirmedException(Udn);

        var act = () => follower.SendDeviceCommandAsync(Udn, Play(), default);

        (await act.Should().ThrowExactlyAsync<TimeoutException>()).WithMessage("*may have been executed*");
        shared.HolderCalls.Should().Be(1, "a command that may have run is never sent again");

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Theory]
    [InlineData(typeof(TimeoutException), typeof(TimeoutException), "*(timeout)*may have been executed*")]
    [InlineData(typeof(ArgumentException), typeof(InvalidOperationException), "*(invalid-argument)*its log has the reason*")]
    [InlineData(typeof(NotSupportedException), typeof(InvalidOperationException), "*(not-supported)*its log has the reason*")]
    [InlineData(typeof(InvalidOperationException), typeof(InvalidOperationException), "*(error)*its log has the reason*")]
    public async Task A_command_that_failed_on_the_holder_times_out_only_when_it_timed_out_there(
        Type thrownOnHolder, Type expected, string message)
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);
        shared.HolderFailure = (Exception)Activator.CreateInstance(thrownOnHolder)!;

        var act = () => follower.SendDeviceCommandAsync(Udn, Play(), default);

        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        thrown.GetType().Should().Be(expected);
        thrown.Message.Should().Match(message);
        thrown.InnerException.Should().BeOfType<PluginHolderCallFailedException>();
        shared.HolderCalls.Should().Be(1, "a command that failed on the holder is never sent again");

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_whose_http_request_timed_out_on_the_holder_times_out_on_the_follower()
    {
        await using var renderer = new MockUpnpRenderer { Udn = Udn };
        var shared = new SharedOwnership();
        var holderEgress = new TimingOutHttpEgress();
        var holder = NewPlugin(shared.ForReplica(), holderEgress);
        await holder.StartAsync(default);
        await holder.ConnectToDeviceAsync(Desc(renderer.Port), volumeMax: 100);
        var follower = NewPlugin(shared.ForReplica());
        await follower.StartAsync(default);
        await holder.TriggerResyncAsync(default);
        holderEgress.StartTimingOut("Play");

        var act = () => follower.SendDeviceCommandAsync(Udn, Play(), default);

        var thrown = (await act.Should().ThrowExactlyAsync<TimeoutException>()).Which;
        thrown.Message.Should().Match("*(timeout)*may have been executed*");
        thrown.InnerException.Should().BeOfType<PluginHolderCallFailedException>()
            .Which.ReasonCode.Should().Be("timeout");
        shared.HolderCalls.Should().Be(1, "a command that may have run is never sent again");

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
        await holder.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_cancelled_while_forwarded_is_cancelled_and_not_sent_again()
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);
        shared.CarrierFailure = new OperationCanceledException();

        var act = () => follower.SendDeviceCommandAsync(Udn, Play(), default);

        await act.Should().ThrowExactlyAsync<OperationCanceledException>();
        shared.HolderCalls.Should().Be(1);

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_raw_command_on_a_follower_is_refused_without_reaching_the_holder()
    {
        var shared = new SharedOwnership();
        var (follower, _) = await FollowerBesidePeerHolderAsync(shared);

        var act = () => follower.SendDeviceCommandAsync(Udn, "Play", "{}", default);

        (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("*typed canonical command path*");
        shared.HolderCalls.Should().Be(0);

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_command_on_a_replica_that_holds_no_lease_never_takes_or_releases_one()
    {
        var shared = new SharedOwnership();
        var (follower, replica) = await FollowerBesidePeerHolderAsync(shared);

        var forwarded = () => follower.SendDeviceCommandAsync(Udn, Play(), default);
        (await forwarded.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("*HolderMoved*NOT executed*");

        const string orphan = "uuid:free-renderer";
        var noHolder = () => follower.SendDeviceCommandAsync(orphan, Play(), default);
        (await noHolder.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("*NoHolder*NOT executed*");

        replica.AcquireAttempts.Should().Be(0, "only the connection loop takes a lease");
        shared.IsHeld(Udn).Should().BeTrue("the peer still holds its lease");
        shared.IsHeld(orphan).Should().BeFalse("the free lease is still free");

        await follower.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(20));
    }
}
