using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Reolink.Simulator;
using Xunit;

namespace Reeve.Plugins.Reolink.Tests;

public class ResilienceTests
{
    [Fact]
    public async Task A_device_that_stops_answering_goes_offline_and_comes_back()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);

        rig.Simulator.Unresponsive = true;

        await rig.UntilAsync(
            () => rig.Host.Recorded.AvailabilityChanges.Last(a => a.DeviceSourceId == Rig.Camera()) is { Online: false }
               && rig.Host.Recorded.AvailabilityChanges.Last(a => a.DeviceSourceId == Rig.Siren()) is { Online: false },
            "camera and siren offline");
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        rig.Plugin.GetHealth().Message.Should().Contain("HTTP 503");

        rig.Simulator.Unresponsive = false;

        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.UntilOnlineAsync(Rig.Siren());
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_command_while_the_device_is_away_fails()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());
        rig.Simulator.Unresponsive = true;
        await rig.UntilAsync(
            () => rig.Host.Recorded.AvailabilityChanges.Last(a => a.DeviceSourceId == Rig.Camera()) is { Online: false }, "offline");

        var send = () => rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));

        await send.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_device_that_forgot_the_session_is_logged_into_again()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera());
        await rig.UntilOnlineAsync(Rig.Camera());

        rig.Simulator.ExpireSessions();

        await rig.UntilAsync(() => rig.Simulator.LoginCount == 2, "a new session");
        await rig.AfterPollsAsync(2);
        rig.Host.Recorded.AvailabilityChanges.Should().NotContain(change => !change.Online);
        rig.Simulator.LoginCount.Should().Be(2);
    }

    [Fact]
    public async Task A_stop_while_the_login_is_answered_leaves_no_session_on_the_device()
    {
        var granted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), prepare: simulator =>
            simulator.BeforeAnswer = command =>
            {
                if (command != "Login")
                {
                    return Task.CompletedTask;
                }

                granted.TrySetResult();
                return released.Task;
            });
        await granted.Task;

        var stopping = rig.Plugin.StopAsync(CancellationToken.None);
        released.SetResult();
        await stopping;

        (rig.Simulator.LoginCount, rig.Simulator.OpenSessions).Should().Be((1, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_does_not_wait_for_a_device_that_no_longer_answers(bool hostGivesUp)
    {
        var host = new TestHost();
        host.Egress.Timeout = Timeout.InfiniteTimeSpan;
        var silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await Rig.StartAsync(
            SimulatedDevice.Camera(), host, describeInterval: TimeSpan.FromMinutes(10),
            stopLimit: hostGivesUp ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(100));
        await rig.UntilOnlineAsync(Rig.Camera());
        rig.Simulator.BeforeChange = () =>
        {
            reached.TrySetResult();
            return silent.Task;
        };
        var running = rig.SendAsync(Rig.Camera(), DeviceType.Camera, DeviceCommandValue.Toggle("camera.light", true));

        try
        {
            await reached.Task;
            rig.Simulator.BeforeAnswer = _ => silent.Task;
            await rig.Plugin.StopAsync(new CancellationToken(hostGivesUp)).WaitAsync(TimeSpan.FromSeconds(20));

            await FluentActions.Awaiting(() => running).Should().ThrowAsync<TimeoutException>();
        }
        finally
        {
            silent.SetResult();
        }
    }

    [Fact]
    public async Task A_device_that_has_not_answered_yet_is_not_reported_healthy()
    {
        var silent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), prepare: simulator =>
            simulator.BeforeAnswer = _ =>
            {
                reached.TrySetResult();
                return silent.Task;
            });
        await reached.Task;

        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unknown);

        silent.SetResult();
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_refused_https_connection_names_the_certificate()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), configure: c => c[ReolinkConfig.UseHttpsKey] = "true");

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded);

        rig.Plugin.GetHealth().Message.Should().Contain("HTTPS").And.Contain(ReolinkConfig.CertificateSha256Key);
    }

    [Fact]
    public async Task A_wrong_password_is_reported_without_repeating_it()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), configure: c => c[ReolinkConfig.PasswordKey] = "not-the-password");

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded);

        rig.Plugin.GetHealth().Message.Should().Contain("check the user name and the password").And.NotContain("not-the-password");
        rig.Host.Recorded.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_password_is_not_tried_again_until_the_long_wait_is_over()
    {
        var clock = new ShiftedClock();
        var ownership = new FakeOwnership();
        await using var rig = await Rig.StartAsync(
            SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership),
            c => c[ReolinkConfig.PasswordKey] = "not-the-password", clock: clock);
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded);

        var probes = ownership.Probes;
        await rig.UntilAsync(() => ownership.Probes >= probes + 5, "five more turns of the loop");
        rig.Simulator.Received.Count(r => r.Command == "Login").Should().Be(1);

        clock.Advance(TimeSpan.FromMinutes(6));
        await rig.UntilAsync(() => rig.Simulator.Received.Count(r => r.Command == "Login") == 2, "a second login");
    }

    [Fact]
    public async Task A_session_is_renewed_without_an_outage_when_the_device_answers_the_logout_with_text()
    {
        var clock = new ShiftedClock();
        await using var rig = await Rig.StartAsync(
            SimulatedDevice.Camera(), clock: clock, prepare: s => s.AnswersLogoutWithText = true);
        await rig.UntilOnlineAsync(Rig.Camera());

        clock.Advance(TimeSpan.FromMinutes(56));
        await rig.UntilAsync(() => rig.Simulator.LoginCount == 2, "the renewed session");
        await rig.AfterPollsAsync(2);

        rig.Host.Recorded.AvailabilityChanges.Should().NotContain(change => !change.Online);
        rig.Simulator.LogoutCount.Should().Be(1);
    }

    [Fact]
    public async Task An_unexpected_failure_shows_in_the_health_until_it_is_over()
    {
        var host = new TestHost();
        host.Events.RefusesDevices = true;
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), host);

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded);
        rig.Plugin.GetHealth().Message.Should().Contain(nameof(InvalidOperationException));

        host.Events.RefusesDevices = false;
        await rig.UntilOnlineAsync(Rig.Camera());
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task The_certificate_fingerprint_is_pinned_for_the_configured_host()
    {
        var fingerprint = string.Concat(Enumerable.Repeat("AB", 32));
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), configure: c =>
        {
            c[ReolinkConfig.UseHttpsKey] = "true";
            c[ReolinkConfig.CertificateSha256Key] = fingerprint;
        });

        rig.Host.Egress.Requested!.TrustedCertificates![rig.Simulator.BaseAddress.Host].Sha256Thumbprints.Should().Equal(fingerprint);
    }

    [Fact]
    public async Task The_fingerprint_of_an_ipv6_device_is_pinned_under_both_spellings()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), stopLimit: TimeSpan.FromMilliseconds(50), configure: c =>
        {
            c[ReolinkConfig.HostKey] = "2001:db8::10";
            c[ReolinkConfig.UseHttpsKey] = "true";
            c[ReolinkConfig.CertificateSha256Key] = new string('A', 64);
        });

        rig.Host.Egress.Requested!.TrustedCertificates!.Keys.Should().BeEquivalentTo("2001:db8::10", "[2001:db8::10]");
    }

    [Fact]
    public async Task Without_outbound_http_the_plugin_says_which_grant_is_missing()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost(grantHttp: false));

        var health = rig.Plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("http.outbound");
        rig.Simulator.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task An_invalid_configuration_is_reported_and_nothing_is_contacted()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), configure: c => c[ReolinkConfig.PortKey] = "http");

        var health = rig.Plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain(ReolinkConfig.PortKey);
        rig.Simulator.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_is_refused_the_lease_stays_a_healthy_follower_and_leaves_the_device_alone()
    {
        var ownership = new FakeOwnership { Grant = false };
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));

        await rig.UntilFollowingAsync();

        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        rig.Simulator.Received.Should().BeEmpty();
        rig.Host.Recorded.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_follower_takes_the_device_once_the_lease_is_free()
    {
        var ownership = new FakeOwnership { Grant = false };
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));
        await rig.UntilFollowingAsync();

        ownership.Grant = true;

        await rig.UntilOnlineAsync(Rig.Camera());
    }

    [Fact]
    public async Task A_replica_that_loses_the_lease_stops_polling_and_does_not_mark_the_camera_offline()
    {
        var ownership = new FakeOwnership();
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));
        await rig.UntilOnlineAsync(Rig.Camera());

        ownership.Revoke();

        await rig.UntilFollowingAsync();
        await rig.UntilAsync(() => ownership.Released == 1, "the lease released");
        rig.Host.Recorded.AvailabilityChanges.Should().NotContain(a => !a.Online);
        rig.Simulator.LogoutCount.Should().Be(1, "a device allows only a few sessions, and the next holder needs one");
        var polls = rig.Simulator.Received.Count;
        var attempts = ownership.Attempts;
        await rig.UntilAsync(() => ownership.Attempts >= attempts + 3, "three more attempts to take the lease");
        rig.Simulator.Received.Count.Should().Be(polls);
    }

    [Fact]
    public async Task A_resync_on_a_follower_goes_to_the_holder()
    {
        var ownership = new FakeOwnership { Grant = false };
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));
        await rig.UntilFollowingAsync();

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        ownership.Resyncs.Should().ContainSingle().Which.Should().Be($"reolink:{Rig.InstanceId}");
    }

    [Fact]
    public async Task A_resync_reads_the_device_again()
    {
        await using var rig = await Rig.StartAsync(SimulatedDevice.Camera(), describeInterval: TimeSpan.FromMinutes(10));
        await rig.UntilOnlineAsync(Rig.Camera());
        rig.Simulator.Change(d => d.Channels[0].FloodlightBrightness = 12);

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await rig.UntilAsync(() => rig.State<CameraDevice>(Rig.Camera()).LightBrightness == 12, "the new brightness");
    }

    [Fact]
    public async Task Stopping_logs_out_and_releases_the_lease()
    {
        var ownership = new FakeOwnership();
        var rig = await Rig.StartAsync(SimulatedDevice.Camera(), new TestHost().With<IPluginConnectionOwnership>(ownership));
        await using var simulator = rig.Simulator;
        await rig.UntilOnlineAsync(Rig.Camera());

        await rig.Plugin.StopAsync(CancellationToken.None);

        simulator.LogoutCount.Should().Be(1);
        ownership.Released.Should().Be(1);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unknown);
    }
}
