using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class CameraCanonicalProjectionTests
{
    [Fact]
    public void Carries_online_through()
    {
        CameraCanonicalProjection.ToCanonical("cam-1", "T", online: true).Online.Should().BeTrue();
        CameraCanonicalProjection.ToCanonical("cam-1", "T", online: false).Online.Should().BeFalse();
    }

    [Fact]
    public void Reports_no_stream_state_at_all()
    {
        CameraCanonicalProjection.ToCanonical("cam-1", "T", online: true).StreamState.Should().BeNull();
    }

    [Fact]
    public void Leaves_everything_an_address_cannot_know_null()
    {
        var device = CameraCanonicalProjection.ToCanonical("cam-1", "T", online: true);

        device.Motion.Should().BeNull();
        device.NightVision.Should().BeNull();
        device.Pan.Should().BeNull();
        device.MicrophoneMuted.Should().BeNull();
        device.PrivacyShutter.Should().BeNull();
    }

    [Fact]
    public void Discovery_advertises_nothing_controllable_and_no_stream_state()
    {
        var discovered = CameraCanonicalProjection.ToDiscovered("cam-1", "Terrace");

        discovered.SourceId.Should().Be("cam-1");
        discovered.FriendlyName.Should().Be("Terrace");
        discovered.StreamState.Should().BeNull();
        discovered.Motion.Should().BeNull();
        discovered.Recording.Should().BeNull();
        discovered.Zoom.Should().BeNull();
    }

    [Fact]
    public void An_attached_source_carries_motion_alongside_online_in_ONE_snapshot()
    {
        var device = CameraCanonicalProjection.ToCanonical(
            "cam-1", "Terrace", online: true,
            new CameraEventSourceState(Motion: true, MotionDetection: true));

        device.Online.Should().BeTrue();
        device.Motion.Should().BeTrue();
        device.MotionDetection.Should().BeTrue();
    }

    [Fact]
    public void Online_is_this_plugins_own_answer_and_no_source_can_speak_to_it()
    {
        var device = CameraCanonicalProjection.ToCanonical(
            "cam-1", "Terrace", online: true,
            new CameraEventSourceState(Motion: false, MotionDetection: false));

        device.Online.Should().BeTrue();
    }

    [Fact]
    public void A_field_the_source_never_reported_stays_unknown_rather_than_false()
    {
        var device = CameraCanonicalProjection.ToCanonical(
            "cam-1", "Terrace", online: true, new CameraEventSourceState(Motion: true));

        device.Motion.Should().BeTrue();
        device.MotionDetection.Should().BeNull();
    }

    [Fact]
    public void Discovery_declares_only_the_traits_the_attached_source_said_it_reports()
    {
        var discovered = CameraCanonicalProjection.ToDiscovered(
            "cam-1", "Terrace", new CameraEventSourceAttach("frigate-events", 90, Motion: true));

        discovered.Motion.Should().NotBeNull();
        discovered.MotionDetection.Should().BeNull("the source did not offer it");
    }

    [Fact]
    public void The_traits_a_source_contributes_are_declared_under_the_catalogs_own_keys()
    {
        var camera = CanonicalCapabilityCatalog.Camera.Select(c => c.Key);

        camera.Should().Contain(
            [CameraCanonicalProjection.MotionKey, CameraCanonicalProjection.MotionDetectionKey],
            "a key of this plugin's invention declares a capability the backend cannot bind");
    }

    [Fact]
    public void What_a_source_reports_is_read_only_because_the_owner_cannot_reach_its_controls()
    {
        var discovered = CameraCanonicalProjection.ToDiscovered(
            "cam-1", "Terrace",
            new CameraEventSourceAttach("frigate-events", 90, Motion: true, MotionDetection: true));

        discovered.Motion!.IsControllable.Should().BeFalse();
        discovered.MotionDetection!.IsControllable.Should().BeFalse();
    }
}
