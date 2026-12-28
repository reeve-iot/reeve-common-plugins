using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public sealed class DlnaRendererIdentityTests
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    private readonly StubRendererNetwork network = new();
    private readonly FakePluginHostServices host = new();
    private readonly ManualTimeProvider clock = new();

    private DlnaRenderer Renderer(RendererDescription? description = null, int? volumeMax = 100) =>
        new(description ?? StubRendererNetwork.Tv, new DlnaSoapInvoker(network.CreateHttpClient()), host, lease: null,
            NullLogger.Instance, volumeMax, clock, onLeaseLost: _ => Task.CompletedTask) { CheckInterval = ScanInterval };

    private static DeviceCommand Play { get; } =
        DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));

    private static DeviceCommand HalfVolume { get; } =
        DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", 50));

    private MediaPlayerDevice Latest => (MediaPlayerDevice)host.DeviceEventSink.CanonicalStateChanges.Last().State;

    private async Task<DlnaRenderer> OfflineRendererAsync()
    {
        var renderer = Renderer();
        await renderer.PollOnceAsync(default);
        network.SwitchOff();
        await renderer.PollOnceAsync(default);
        network.SwitchOn();
        return renderer;
    }

    [Fact]
    public async Task Another_device_at_the_address_is_not_shown_as_the_renderer_that_was_there()
    {
        await using var renderer = await OfflineRendererAsync();
        network.Udn = "uuid:other";

        await renderer.PollOnceAsync(default);

        renderer.Online.Should().BeFalse();
        host.DeviceEventSink.AvailabilityChanges.Select(a => a.Online).Should().Equal(true, false);
        host.DeviceEventSink.CanonicalStateChanges.Should().ContainSingle();
    }

    [Fact]
    public async Task Another_device_at_the_address_gets_no_command_of_the_renderer_that_was_there()
    {
        await using var renderer = await OfflineRendererAsync();
        network.Udn = "uuid:other";

        var act = () => renderer.SendTypedCommandAsync(Play, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another device*not sent*");
        network.Actions.Should().BeEmpty();
    }

    [Fact]
    public async Task A_renderer_that_changed_hands_before_the_first_poll_is_not_shown()
    {
        network.Udn = "uuid:other";
        await using var renderer = Renderer();

        await renderer.PollOnceAsync(default);

        host.DeviceEventSink.Discovered.Should().BeEmpty();
        host.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_swapped_without_a_failed_poll_gets_no_command_once_the_last_check_is_too_old()
    {
        await using var renderer = Renderer();
        await renderer.PollOnceAsync(default);
        network.Udn = "uuid:other";
        clock.Advance(DlnaRenderer.CheckLifetime);
        await renderer.PollOnceAsync(default);

        var act = () => renderer.SendTypedCommandAsync(Play, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another device*not sent*");
        network.Actions.Should().BeEmpty();
        await renderer.PollOnceAsync(default);
        host.DeviceEventSink.AvailabilityChanges.Select(a => a.Online).Should().Equal(true, false);
    }

    [Fact]
    public async Task A_device_swapped_without_a_failed_poll_is_noticed_by_a_poll_after_the_scan_interval()
    {
        await using var renderer = Renderer();
        await renderer.PollOnceAsync(default);
        network.Udn = "uuid:other";
        clock.Advance(ScanInterval);

        await renderer.PollOnceAsync(default);

        renderer.Online.Should().BeFalse();
        host.DeviceEventSink.AvailabilityChanges.Select(a => a.Online).Should().Equal(true, false);
    }

    [Fact]
    public async Task Polls_within_the_scan_interval_share_one_check()
    {
        await using var renderer = Renderer();
        await renderer.PollOnceAsync(default);
        var checks = network.DescriptionReads;

        for (var poll = 0; poll < 5; poll++) await renderer.PollOnceAsync(default);

        network.DescriptionReads.Should().Be(checks);
    }

    public enum Fault { NotFound, ServerError, BrokenXml, NoUdn, NoName, NoAvTransport }

    private void Break(Fault fault)
    {
        network.DescriptionStatus = fault switch
        {
            Fault.NotFound => System.Net.HttpStatusCode.NotFound,
            Fault.ServerError => System.Net.HttpStatusCode.InternalServerError,
            _ => System.Net.HttpStatusCode.OK,
        };
        network.Description = fault switch
        {
            Fault.BrokenXml => xml => xml[..^10],
            Fault.NoUdn => xml => xml.Replace("UDN>", "Id>", StringComparison.Ordinal),
            Fault.NoName => xml => xml.Replace("friendlyName>", "Id>", StringComparison.Ordinal),
            Fault.NoAvTransport => xml => xml.Replace("AVTransport", "Other", StringComparison.Ordinal),
            _ => xml => xml,
        };
    }

    [Theory]
    [InlineData(Fault.NotFound)]
    [InlineData(Fault.ServerError)]
    [InlineData(Fault.BrokenXml)]
    [InlineData(Fault.NoUdn)]
    [InlineData(Fault.NoName)]
    [InlineData(Fault.NoAvTransport)]
    public async Task A_renderer_without_a_readable_description_takes_commands_and_comes_back(Fault fault)
    {
        await using var renderer = await OfflineRendererAsync();
        Break(fault);

        await renderer.SendTypedCommandAsync(Play, default);
        await renderer.PollOnceAsync(default);

        network.Actions.Should().ContainSingle();
        renderer.Online.Should().BeTrue();
    }

    [Fact]
    public async Task A_renderer_whose_description_hangs_comes_back()
    {
        await using var renderer = await OfflineRendererAsync();
        network.HangingPath = "/desc.xml";

        await ElapseAsync(renderer.PollOnceAsync(default));

        renderer.Online.Should().BeTrue();
    }

    [Fact]
    public async Task A_description_that_cannot_be_read_does_not_count_as_a_check()
    {
        await using var renderer = await OfflineRendererAsync();
        Break(Fault.ServerError);
        await renderer.PollOnceAsync(default);
        network.DescriptionStatus = System.Net.HttpStatusCode.OK;
        network.Udn = "uuid:other";

        var act = () => renderer.SendTypedCommandAsync(Play, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another device*not sent*");
        network.Actions.Should().BeEmpty();
    }

    private async Task ElapseAsync(Task done)
    {
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + DlnaRenderer.DocumentTimeout);
        clock.Advance(DlnaRenderer.DocumentTimeout);
        await done.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Commands_shortly_after_each_other_share_one_check()
    {
        await using var renderer = Renderer();
        await renderer.PollOnceAsync(default);
        var checks = network.DescriptionReads;

        for (var sent = 0; sent < 5; sent++) await renderer.SendTypedCommandAsync(Play, default);

        network.DescriptionReads.Should().Be(checks);
    }

    [Fact]
    public async Task The_same_renderer_takes_commands_as_soon_as_it_answers_again()
    {
        await using var renderer = await OfflineRendererAsync();

        await renderer.SendTypedCommandAsync(Play, default);

        network.Actions.Should().ContainSingle().Which.Should().Contain("<u:Play ");
    }

    [Fact]
    public async Task The_device_that_took_over_an_address_is_shown_as_a_device_of_its_own()
    {
        await using var plugin = new DlnaPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string>
            {
                ["DiscoveryMode"] = "StaticOnly", ["StaticRenderers"] = StubRendererNetwork.Tv.DescriptionUrl,
                ["ScanIntervalMinutes"] = "5", ["PollIntervalSeconds"] = "10",
            },
            host.With<IHttpEgress>(network)) { Clock = clock };
        await plugin.StartAsync(default);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + ScanInterval);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + PollInterval);
        network.SwitchOff();
        clock.Advance(PollInterval);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + PollInterval);

        network.Udn = "uuid:other";
        network.SwitchOn();
        clock.Advance(ScanInterval);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + ScanInterval);

        var renderers = (Dictionary<string, Dictionary<string, object?>>)(await plugin.CollectAsync(default))["renderers"]!;
        renderers.Keys.Should().BeEquivalentTo("uuid:tv", "uuid:other");
        renderers["uuid:tv"]["online"].Should().Be(false);
    }

    [Fact]
    public async Task A_volume_range_that_could_not_be_read_is_read_again_by_the_next_poll()
    {
        network.VolumeRangeUnreachable = true;
        await using var renderer = Renderer(StubRendererNetwork.TvWithVolume, volumeMax: null);
        await renderer.PollOnceAsync(default);
        Latest.Volume.Should().BeNull("25 of an unknown maximum is no percentage");

        network.VolumeRangeUnreachable = false;
        await renderer.PollOnceAsync(default);
        Latest.Volume.Should().Be(50);

        await renderer.SendTypedCommandAsync(HalfVolume, default);
        network.Actions.Should().ContainSingle().Which.Should().Contain("<DesiredVolume>25</DesiredVolume>");
    }

    [Fact]
    public async Task A_volume_is_not_sent_while_its_range_is_unknown()
    {
        await using var renderer = Renderer(StubRendererNetwork.TvWithVolume, volumeMax: null);
        network.VolumeRangeUnreachable = true;
        await renderer.PollOnceAsync(default);

        var act = () => renderer.SendTypedCommandAsync(HalfVolume, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*volume range*not sent*");
        network.Actions.Should().BeEmpty();
        await renderer.SendTypedCommandAsync(Play, default);
        network.Actions.Should().ContainSingle();
    }

    [Fact]
    public async Task A_volume_range_that_never_answers_ends_in_the_whole_percent_scale_until_it_is_read()
    {
        network.VolumeRangeUnreachable = true;
        await using var renderer = Renderer(StubRendererNetwork.TvWithVolume, volumeMax: null);
        for (var read = 0; read < DlnaRenderer.VolumeRangeAttempts; read++) await renderer.PollOnceAsync(default);
        var reads = network.VolumeRangeReads;

        await renderer.SendTypedCommandAsync(HalfVolume, default);
        Latest.Volume.Should().Be(25);
        network.Actions.Should().ContainSingle().Which.Should().Contain("<DesiredVolume>50</DesiredVolume>");
        network.VolumeRangeReads.Should().Be(reads, "a command does not wait for a range that never answers");

        clock.Advance(DlnaRenderer.RangeRetryPeriod + ScanInterval);
        await renderer.PollOnceAsync(default);
        await renderer.PollOnceAsync(default);
        network.VolumeRangeReads.Should().Be(reads + 1, "a range that never answers is not asked for on every poll for good");

        network.VolumeRangeUnreachable = false;
        clock.Advance(ScanInterval);
        await renderer.PollOnceAsync(default);
        Latest.Volume.Should().Be(50);
    }

    [Fact]
    public async Task A_volume_range_that_answers_soon_after_the_fallback_is_used_by_the_next_poll()
    {
        network.VolumeRangeUnreachable = true;
        await using var renderer = Renderer(StubRendererNetwork.TvWithVolume, volumeMax: null);
        for (var read = 0; read < DlnaRenderer.VolumeRangeAttempts; read++) await renderer.PollOnceAsync(default);

        network.VolumeRangeUnreachable = false;
        await renderer.PollOnceAsync(default);

        Latest.Volume.Should().Be(50);
    }

    [Fact]
    public async Task Volume_commands_at_the_same_time_share_one_reading_of_the_range()
    {
        await using var renderer = Renderer(StubRendererNetwork.TvWithVolume, volumeMax: null);
        network.VolumeRangeUnreachable = true;
        await renderer.PollOnceAsync(default);
        var reads = network.VolumeRangeReads;
        network.VolumeRangeUnreachable = false;
        network.HangingPath = "/rc.xml";

        var commands = Enumerable.Range(0, 3).Select(_ => renderer.SendTypedCommandAsync(HalfVolume, default)).ToArray();
        await ElapseAsync(Task.WhenAny(Task.WhenAll(commands)));

        commands.Should().OnlyContain(command => command.IsFaulted);
        network.VolumeRangeReads.Should().Be(reads + 1);
        network.Actions.Should().BeEmpty();
    }

    [Fact]
    public async Task A_poll_that_was_running_when_a_command_found_another_device_does_not_hide_it()
    {
        await using var renderer = Renderer();
        await renderer.PollOnceAsync(default);
        clock.Advance(DlnaRenderer.CheckLifetime);
        var held = network.Held["/av"] = new HeldRequest();
        var poll = renderer.PollOnceAsync(default);
        await held.Sent;
        network.Udn = "uuid:other";
        var command = () => renderer.SendTypedCommandAsync(Play, default);
        await command.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another device*not sent*");

        held.Pass();
        await poll;
        await renderer.PollOnceAsync(default);

        renderer.Online.Should().BeFalse();
        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeFalse();
    }

    [Fact]
    public async Task A_command_waiting_for_the_check_when_the_renderer_is_released_is_not_sent()
    {
        var renderer = await OfflineRendererAsync();
        var held = network.Held["/desc.xml"] = new HeldRequest();
        var command = renderer.SendTypedCommandAsync(Play, default);
        await held.Sent;

        await renderer.DisposeAsync();
        held.Pass();

        await command.Awaiting(c => c).Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        network.Actions.Should().BeEmpty();
    }

    [Fact]
    public async Task A_volume_range_that_hangs_does_not_hold_up_the_poll()
    {
        network.HangingPath = "/rc.xml";
        await using var renderer = Renderer(StubRendererNetwork.TvWithVolume, volumeMax: null);

        await ElapseAsync(renderer.PollOnceAsync(default));

        renderer.Online.Should().BeTrue();
    }

    [Fact]
    public async Task A_server_error_for_the_volume_range_is_asked_again_by_the_next_poll()
    {
        network.VolumeRangeStatus = System.Net.HttpStatusCode.InternalServerError;
        await using var renderer = Renderer(StubRendererNetwork.TvWithVolume, volumeMax: null);
        await renderer.PollOnceAsync(default);
        Latest.Volume.Should().BeNull();

        network.VolumeRangeStatus = System.Net.HttpStatusCode.OK;
        await renderer.PollOnceAsync(default);

        Latest.Volume.Should().Be(50);
    }

    [Fact]
    public async Task A_renderer_that_refuses_to_describe_its_volume_range_uses_the_whole_percent_scale()
    {
        network.VolumeRangeStatus = System.Net.HttpStatusCode.NotFound;
        await using var renderer = Renderer(StubRendererNetwork.TvWithVolume, volumeMax: null);

        await renderer.PollOnceAsync(default);

        Latest.Volume.Should().Be(25);
    }
}
