using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.RtspCamera.Onvif;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class PtzAxesTests
{
    private static readonly PtzRange Range = new(-1, 1, -0.5, 1);

    private static DeviceCommand Command(params (string Key, double Value)[] values)
        => new(DeviceType.Camera, values.Select(v => DeviceCommandValue.Number(v.Key, v.Value)).ToList());

    [Fact]
    public void A_reported_position_aimed_back_at_is_the_same_point()
    {
        var status = new PtzStatus(0.25, -0.4, false);

        var (x, y) = PtzAxes.Target(Command(
            (PtzAxes.PanKey, PtzAxes.PanDegrees(status)!.Value),
            (PtzAxes.TiltKey, PtzAxes.TiltDegrees(status)!.Value)), Range);

        x.Should().BeApproximately(0.25, 1e-9);
        y.Should().BeApproximately(-0.4, 1e-9);
    }

    [Fact]
    public void The_declared_ends_of_each_axis_are_the_ends_of_the_cameras_range()
    {
        var (minX, _) = PtzAxes.Target(Command((PtzAxes.PanKey, PtzAxes.Pan(Range).MinValue!.Value)), Range);
        var (_, maxY) = PtzAxes.Target(Command((PtzAxes.TiltKey, PtzAxes.Tilt(Range).MaxValue!.Value)), Range);

        (minX, maxY).Should().Be((Range.MinX, Range.MaxY));
    }

    [Fact]
    public void A_target_beyond_the_range_stops_at_its_end()
    {
        PtzAxes.Target(Command((PtzAxes.TiltKey, -1000)), Range).Y.Should().Be(Range.MinY);
    }

    [Fact]
    public void An_axis_the_command_leaves_out_stays_unset()
    {
        PtzAxes.Target(Command((PtzAxes.PanKey, 45)), Range).Y.Should().BeNull();
    }

    [Fact]
    public void Refuses_any_other_capability()
    {
        var zoom = () => PtzAxes.Target(Command(("camera.zoom", 50)), Range);

        zoom.Should().Throw<NotSupportedException>().WithMessage("*camera.zoom*");
    }

    [Fact]
    public void An_unknown_position_stays_unknown()
    {
        var status = new PtzStatus(null, null, null);

        (PtzAxes.PanDegrees(status), PtzAxes.TiltDegrees(status)).Should().Be((null, null));
    }
}
