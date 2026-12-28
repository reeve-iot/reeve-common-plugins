using System.Xml.Linq;

namespace Reeve.Plugins.Onvif.Camera;

internal static class CameraNames
{
    public static readonly XNamespace Media2 = "http://www.onvif.org/ver20/media/wsdl";
    public static readonly XNamespace Events = "http://www.onvif.org/ver10/events/wsdl";
    public static readonly XNamespace Notification = "http://docs.oasis-open.org/wsn/b-2";

    public const string ZoomPositionSpace = "http://www.onvif.org/ver10/tptz/ZoomSpaces/PositionGenericSpace";
}
