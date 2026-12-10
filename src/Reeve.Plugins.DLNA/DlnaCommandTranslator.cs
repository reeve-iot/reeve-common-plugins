using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;
using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.DLNA;

internal sealed record DlnaWireCommand(DlnaService Service, string Action, IReadOnlyList<(string Name, string Value)> Args);

internal static class DlnaCommandTranslator
{
    private const string InstanceIdArgument = "InstanceID";

    public static DlnaWireCommand Translate(DeviceCommand command, int volumeMax)
    {
        var r = new DeviceCommandReader(command);

        if (r.GetTokenWire("mediaplayer.command", DlnaCanonicalMaps.CommandAction) is { } action)
        {
            var args = new List<(string, string)> { (InstanceIdArgument, "0") };
            if (action == "Play") args.Add(("Speed", "1"));
            return new DlnaWireCommand(DlnaService.AvTransport, action, args);
        }

        if (r.GetNumber("mediaplayer.volume") is { } pct)
        {
            var desired = volumeMax == 100
                ? (int)Math.Round(Math.Clamp(pct, 0d, 100d), MidpointRounding.AwayFromZero)
                : UnitConverters.PercentToVendorBrightness(pct, volumeMax);
            return new DlnaWireCommand(DlnaService.RenderingControl, "SetVolume",
                [(InstanceIdArgument, "0"), ("Channel", "Master"), ("DesiredVolume", desired.ToString())]);
        }

        if (r.GetToggle("mediaplayer.isMuted") is { } muted)
            return new DlnaWireCommand(DlnaService.RenderingControl, "SetMute",
                [(InstanceIdArgument, "0"), ("Channel", "Master"), ("DesiredMute", muted ? "1" : "0")]);

        if (r.GetNumber("mediaplayer.position") is { } seconds)
            return new DlnaWireCommand(DlnaService.AvTransport, "Seek",
                [(InstanceIdArgument, "0"), ("Unit", "REL_TIME"), ("Target", ToUpnpDuration(seconds))]);

        if (r.GetOpenEnumText("mediaplayer.source") is { } src)
            return new DlnaWireCommand(DlnaService.AvTransport, "SetAVTransportURI",
                [(InstanceIdArgument, "0"), ("CurrentURI", src), ("CurrentURIMetaData", "")]);

        throw new InvalidOperationException("The command carries no value a DLNA renderer accepts.");
    }

    private static string ToUpnpDuration(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}
