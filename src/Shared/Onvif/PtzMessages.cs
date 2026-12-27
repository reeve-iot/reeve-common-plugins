using System.Xml.Linq;

namespace Reeve.Plugins.Shared.Onvif;

public sealed record PtzRange(double MinX, double MaxX, double MinY, double MaxY);

public sealed record PtzStatus(double? X, double? Y, bool? Moving);

internal static class PtzMessages
{
    public const string PositionGenericSpace = "http://www.onvif.org/ver10/tptz/PanTiltSpaces/PositionGenericSpace";

    public static XElement GetStatus(string profileToken) =>
        new(OnvifNames.Ptz + "GetStatus", new XElement(OnvifNames.Ptz + "ProfileToken", profileToken));

    public static PtzStatus ReadStatus(XElement reply)
    {
        var status = reply.Child("PTZStatus");
        var panTilt = status.Child("Position").Child("PanTilt");
        return new PtzStatus(
            OnvifXml.Number((string?)panTilt?.Attribute("x")),
            OnvifXml.Number((string?)panTilt?.Attribute("y")),
            Moving(status.Child("MoveStatus").Text("PanTilt")));
    }

    public static bool? Moving(string? moveStatus) => moveStatus switch
    {
        "MOVING" => true,
        "IDLE" => false,
        _ => null,
    };

    public static XElement PanTilt(double x, double y) =>
        new(OnvifNames.Schema + "PanTilt",
            new XAttribute("x", OnvifXml.Number(x)),
            new XAttribute("y", OnvifXml.Number(y)),
            new XAttribute("space", PositionGenericSpace));

    public static XElement AbsoluteMove(string profileToken, params XElement?[] position) =>
        new(OnvifNames.Ptz + "AbsoluteMove",
            new XElement(OnvifNames.Ptz + "ProfileToken", profileToken),
            new XElement(OnvifNames.Ptz + "Position", position));

    public static XElement GetNode(string nodeToken) =>
        new(OnvifNames.Ptz + "GetNode", new XElement(OnvifNames.Ptz + "NodeToken", nodeToken));

    public static XElement GetNodes() => new(OnvifNames.Ptz + "GetNodes");

    public static PtzRange? AbsoluteRange(XElement? node)
    {
        var space = node.Child("SupportedPTZSpaces").Children("AbsolutePanTiltPositionSpace")
            .FirstOrDefault(s => s.Text("URI") == PositionGenericSpace);
        if (space is null)
        {
            return null;
        }

        var range = new PtzRange(
            Bound(space, "XRange", "Min") ?? -1, Bound(space, "XRange", "Max") ?? 1,
            Bound(space, "YRange", "Min") ?? -1, Bound(space, "YRange", "Max") ?? 1);
        return range.MinX < range.MaxX && range.MinY < range.MaxY ? range : null;
    }

    public static double? Bound(XElement space, string axis, string end) => OnvifXml.Number(space.Child(axis).Text(end));
}
