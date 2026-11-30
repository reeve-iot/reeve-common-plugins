using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class RtspCameraPluginTests
{
    private static readonly Guid Instance = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static Dictionary<string, string> Config() => new()
    {
        ["CameraName"] = "Terrace",
        ["StreamUrl"] = "rtsp://192.0.2.10:8554/c922",
    };

    private sealed class TestClock(DateTimeOffset start)
    {
        private long _ticks = start.UtcTicks;

        public DateTimeOffset Now => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private static RtspCameraPlugin FastPlugin(
        IReadOnlyDictionary<string, string> config, FakePluginHostServices host, TestClock? clock = null)
        => new(Instance, config, host)
        {
            ReconcileInterval = TimeSpan.FromMilliseconds(4),
            UtcNow = clock is null ? () => DateTimeOffset.UtcNow : () => clock.Now,
        };

    private static async Task WaitUntil(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(5);
        }

        condition().Should().BeTrue(because);
    }

    private static int Published(FakePluginHostServices host) => host.DeviceEventSink.CanonicalStateChanges.Count;

    [Fact]
    public async Task Publishes_the_camera_on_start_without_asking_anything_else_first()
    {
        var host = new FakePluginHostServices();

        await using var plugin = new RtspCameraPlugin(Instance, Config(), host);
        await plugin.StartAsync(CancellationToken.None);

        host.DeviceEventSink.Discovered.Should().ContainSingle()
            .Which.Should().BeOfType<DiscoveredCameraDevice>()
            .Which.FriendlyName.Should().Be("Terrace");
        host.DeviceEventSink.CanonicalStateChanges.Should().ContainSingle()
            .Which.State.Should().BeOfType<CameraDevice>()
            .Which.Online.Should().BeTrue();
    }

    [Fact]
    public async Task Keeps_saying_the_camera_is_there_rather_than_falling_silent()
    {
        var host = new FakePluginHostServices();

        await using var plugin = FastPlugin(Config(), host);
        await plugin.StartAsync(CancellationToken.None);

        await WaitUntil(() => Published(host) >= 3, "the loop republishes the camera on every tick");
        host.DeviceEventSink.AvailabilityChanges.Should().NotBeEmpty().And.OnlyContain(change => change.Online);
    }

    [Fact]
    public async Task Keeps_publishing_after_the_request_that_started_the_plugin_is_aborted()
    {
        var host = new FakePluginHostServices();

        await using var plugin = FastPlugin(Config(), host);
        using var request = new CancellationTokenSource();
        await plugin.StartAsync(request.Token);

        await request.CancelAsync();
        var afterAbort = Published(host);

        await WaitUntil(() => Published(host) > afterAbort,
            "an aborted HTTP request must not kill the plugin's own loop");
    }

    [Fact]
    public async Task Still_honours_the_start_token_while_StartAsync_itself_is_running()
    {
        var host = new FakePluginHostServices();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await using var plugin = FastPlugin(Config(), host);
        var act = async () => await plugin.StartAsync(cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Stops_publishing_once_the_plugin_is_stopped()
    {
        var host = new FakePluginHostServices();

        await using var plugin = FastPlugin(Config(), host);
        await plugin.StartAsync(CancellationToken.None);
        await WaitUntil(() => Published(host) >= 2, "the loop must be running before we stop it");

        await plugin.StopAsync(CancellationToken.None);
        var afterStop = Published(host);
        await Task.Delay(100);

        Published(host).Should().Be(afterStop, "nothing may be published after StopAsync");
    }

    [Fact]
    public async Task Starting_twice_leaves_one_loop_that_a_single_stop_ends()
    {
        var host = new FakePluginHostServices();

        await using var plugin = FastPlugin(Config(), host);
        await plugin.StartAsync(CancellationToken.None);
        await plugin.StartAsync(CancellationToken.None);
        await WaitUntil(() => Published(host) >= 3, "the loop must be running before we stop it");

        await plugin.StopAsync(CancellationToken.None);
        var afterStop = Published(host);
        await Task.Delay(100);

        Published(host).Should().Be(afterStop, "one stop must end every loop the starts created");
    }

    [Fact]
    public async Task Survives_a_tick_that_throws()
    {
        var host = new FakePluginHostServices();
        var reads = 0;

        await using var plugin = new RtspCameraPlugin(Instance, Config(), host)
        {
            ReconcileInterval = TimeSpan.FromMilliseconds(4),
            UtcNow = () => Interlocked.Increment(ref reads) is > 2 and < 6
                ? throw new InvalidOperationException("the clock is unhappy")
                : DateTimeOffset.UtcNow,
        };
        await plugin.StartAsync(CancellationToken.None);

        await WaitUntil(() => Volatile.Read(ref reads) >= 12, "one failed tick must not end the loop");
        await WaitUntil(() => Published(host) >= 2, "and the ticks after it must still publish");
    }

    [Fact]
    public async Task Publishes_nothing_when_the_configuration_is_invalid()
    {
        var host = new FakePluginHostServices();
        var config = Config();
        config["StreamUrl"] = "http://not-rtsp/x";

        await using var plugin = FastPlugin(config, host);
        await plugin.StartAsync(CancellationToken.None);
        await Task.Delay(50);

        host.DeviceEventSink.Discovered.Should().BeEmpty();
        host.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task Reports_healthy_once_the_camera_is_configured()
    {
        var host = new FakePluginHostServices();

        await using var plugin = new RtspCameraPlugin(Instance, Config(), host);
        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task Reports_the_configuration_problem_instead_of_pretending_to_be_healthy()
    {
        var host = new FakePluginHostServices();
        var config = Config();
        config["StreamUrl"] = "http://not-rtsp/x";

        await using var plugin = new RtspCameraPlugin(Instance, config, host);
        await plugin.StartAsync(CancellationToken.None);

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().NotBeNullOrWhiteSpace();
        health.Message.Should().Contain(CameraConfiguration.StreamUrlKey);
    }

    [Fact]
    public async Task Refuses_a_string_device_command_by_throwing()
    {
        var host = new FakePluginHostServices();

        await using var plugin = new RtspCameraPlugin(Instance, Config(), host);
        await plugin.StartAsync(CancellationToken.None);

        var act = async () => await plugin.SendDeviceCommandAsync(
            $"camera-{Instance}", "nightVision", "true", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Resync_says_the_whole_camera_again_and_does_not_start_a_second_loop()
    {
        var host = new FakePluginHostServices();

        await using var plugin = new RtspCameraPlugin(Instance, Config(), host);
        await plugin.StartAsync(CancellationToken.None);

        await plugin.TriggerResyncAsync(CancellationToken.None);
        await Task.Delay(150);

        host.DeviceEventSink.Discovered.Should().HaveCount(2,
            "which traits the camera offers is exactly the set an attached source declared, so a resync "
          + "has to re-declare the device and not only its state");
        Published(host).Should().Be(2, "a resync adds exactly one snapshot and does not start a second loop");
    }

    [Fact]
    public async Task Resync_after_the_plugin_was_stopped_publishes_nothing()
    {
        var host = new FakePluginHostServices();

        await using var plugin = new RtspCameraPlugin(Instance, Config(), host);
        await plugin.StartAsync(CancellationToken.None);
        await plugin.StopAsync(CancellationToken.None);
        var afterStop = Published(host);

        await plugin.TriggerResyncAsync(CancellationToken.None);

        Published(host).Should().Be(afterStop, "a stopped plugin publishes nothing, not even on a resync");
    }

    [Fact]
    public async Task Stamps_the_snapshot_with_this_plugins_own_clock()
    {
        var host = new FakePluginHostServices();
        var clock = new TestClock(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));

        await using var plugin = FastPlugin(Config(), host, clock);
        await plugin.StartAsync(CancellationToken.None);

        host.DeviceEventSink.CanonicalStateChanges.First().State
            .Should().BeOfType<CameraDevice>()
            .Which.LastUpdateUtc.Should().Be(clock.Now);
    }

    [Fact]
    public void Does_not_advertise_the_typed_command_path()
    {
        var host = new FakePluginHostServices();

        var plugin = new RtspCameraPlugin(Instance, Config(), host);

        plugin.SupportsTypedCommands.Should().BeFalse();
    }
}
