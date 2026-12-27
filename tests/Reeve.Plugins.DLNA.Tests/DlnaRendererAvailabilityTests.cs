using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public sealed class DlnaRendererAvailabilityTests
{
    private readonly StubRendererNetwork network = new();
    private readonly FakePluginHostServices host = new();

    private DlnaRenderer Renderer(IPluginConnectionLease? lease = null) =>
        new(StubRendererNetwork.Tv, new DlnaSoapInvoker(network.CreateHttpClient()), host, lease, NullLogger.Instance,
            volumeMax: 100, new ManualTimeProvider(), onLeaseLost: _ => Task.CompletedTask);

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
}
