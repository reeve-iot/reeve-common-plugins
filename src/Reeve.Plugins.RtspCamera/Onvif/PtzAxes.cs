using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.RtspCamera.Onvif;

public static class PtzAxes
{
    public const string PanKey = "camera.pan";
    public const string TiltKey = "camera.tilt";
    public const string MovingKey = "camera.ptzMoving";

    public const double PanDegreesPerUnit = 180;
    public const double TiltDegreesPerUnit = 90;

    private const string Degree = "degree";

    public static DiscoveredNumericFeature Pan(PtzRange range) =>
        new(PanKey, "Pan", IsControllable: true,
            range.MinX * PanDegreesPerUnit, range.MaxX * PanDegreesPerUnit, Step: null, Degree);

    public static DiscoveredNumericFeature Tilt(PtzRange range) =>
        new(TiltKey, "Tilt", IsControllable: true,
            range.MinY * TiltDegreesPerUnit, range.MaxY * TiltDegreesPerUnit, Step: null, Degree);

    public static DiscoveredToggleFeature Moving { get; } = new(MovingKey, "Moving", IsControllable: false);

    public static double? PanDegrees(PtzStatus status) => status.X * PanDegreesPerUnit;

    public static double? TiltDegrees(PtzStatus status) => status.Y * TiltDegreesPerUnit;

    public static (double? X, double? Y) Target(DeviceCommand command, PtzRange range)
    {
        double? x = null, y = null;
        foreach (var value in command.Values)
        {
            var degrees = value.NumberValue
                ?? throw new ArgumentException($"{value.Key} needs a number, and the command carried none.");
            switch (value.Key)
            {
                case PanKey: x = Math.Clamp(degrees / PanDegreesPerUnit, range.MinX, range.MaxX); break;
                case TiltKey: y = Math.Clamp(degrees / TiltDegreesPerUnit, range.MinY, range.MaxY); break;
                default: throw new NotSupportedException($"This camera takes pan and tilt only, not {value.Key}.");
            }
        }

        return (x, y);
    }
}
