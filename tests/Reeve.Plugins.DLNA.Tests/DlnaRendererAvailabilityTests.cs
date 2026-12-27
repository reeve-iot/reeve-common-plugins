using AwesomeAssertions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public sealed class DlnaRendererAvailabilityTests
{
    private readonly StubRendererNetwork network = new();
    private readonly FakePluginHostServices host = new();
    private readonly ManualTimeProvider clock = new();
    private readonly WarningRecorder log = new();

    private DlnaRenderer Renderer(IPluginConnectionLease? lease = null) =>
        new(StubRendererNetwork.Tv, new DlnaSoapInvoker(network.CreateHttpClient()), host, lease, log,
            volumeMax: 100, clock, onLeaseLost: _ => Task.CompletedTask);

    private IEnumerable<bool> Availability => host.DeviceEventSink.AvailabilityChanges.Select(a => a.Online);

    [Fact]
    public async Task A_renderer_that_cannot_be_read_from_the_first_poll_is_reported_offline_once()
    {
        network.SwitchOff();
        await using var renderer = Renderer();

        await renderer.PollOnceAsync(default);
        await renderer.PollOnceAsync(default);

        renderer.Online.Should().BeFalse();
        Availability.Should().Equal(false);
    }

    [Fact]
    public async Task A_renderer_that_answers_after_failed_polls_is_reported_online()
    {
        network.SwitchOff();
        await using var renderer = Renderer();
        await renderer.PollOnceAsync(default);

        network.SwitchOn();
        await renderer.PollOnceAsync(default);

        renderer.Online.Should().BeTrue();
        Availability.Should().Equal(false, true);
    }

    [Fact]
    public async Task A_poll_that_fails_after_the_renderer_was_released_publishes_nothing()
    {
        var renderer = Renderer(new FakeLease("uuid:tv"));
        await renderer.PollOnceAsync(default);
        var held = network.HoldNextRequests();
        var poll = renderer.PollOnceAsync(default);
        await held.Sent;

        var release = renderer.DisposeAsync().AsTask();
        held.Fail();
        await release;
        await poll;

        Availability.Should().Equal([true], "the new lease holder reports the renderer from now on");
    }

    [Fact]
    public async Task A_poll_that_fails_once_the_lease_is_lost_does_not_report_the_renderer_offline()
    {
        var lease = new FakeLease("uuid:tv");
        await using var renderer = Renderer(lease);
        await renderer.PollOnceAsync(default);

        lease.SetLost();
        network.SwitchOff();
        await renderer.PollOnceAsync(default);

        Availability.Should().Equal([true], "the new lease holder reports the renderer from now on");
    }

    [Fact]
    public async Task A_renderer_that_answers_again_once_the_lease_is_lost_is_not_reported_by_its_old_holder()
    {
        var lease = new FakeLease("uuid:tv");
        await using var renderer = Renderer(lease);
        await renderer.PollOnceAsync(default);
        network.SwitchOff();
        await renderer.PollOnceAsync(default);
        var published = host.DeviceEventSink.CanonicalStateChanges.Count;

        lease.SetLost();
        network.SwitchOn();
        await renderer.PollOnceAsync(default);

        Availability.Should().Equal([true, false], "the new lease holder has reported the renderer offline already and would not repeat it");
        host.DeviceEventSink.CanonicalStateChanges.Should().HaveCount(published);
    }

    [Fact]
    public async Task The_lease_is_not_probed_while_the_availability_stays_the_same()
    {
        var lease = new FakeLease("uuid:tv");
        await using var renderer = Renderer(lease);
        await renderer.PollOnceAsync(default);
        var probes = lease.Probes;

        await renderer.PollOnceAsync(default);
        await renderer.PollOnceAsync(default);

        lease.Probes.Should().Be(probes);
    }

    [Fact]
    public async Task A_lease_probe_that_hangs_counts_as_a_lost_lease()
    {
        var lease = new FakeLease("uuid:tv");
        await using var renderer = Renderer(lease);
        await renderer.PollOnceAsync(default);

        lease.Hang();
        network.SwitchOff();
        var givenUp = clock.WhenArmedAtAsync(clock.GetUtcNow() + DlnaRenderer.LeaseProbeTimeout);
        var poll = renderer.PollOnceAsync(default);
        await givenUp;
        clock.Advance(DlnaRenderer.LeaseProbeTimeout);
        await poll.WaitAsync(TimeSpan.FromSeconds(30));

        renderer.Online.Should().BeFalse();
        Availability.Should().Equal(true);
    }

    [Fact]
    public async Task Nothing_is_logged_about_going_offline_once_the_lease_is_lost()
    {
        var lease = new FakeLease("uuid:tv");
        await using var renderer = Renderer(lease);
        await renderer.PollOnceAsync(default);

        lease.SetLost();
        network.SwitchOff();
        await renderer.PollOnceAsync(default);
        await renderer.PollOnceAsync(default);

        log.Warnings.Should().BeEmpty();
    }
}
