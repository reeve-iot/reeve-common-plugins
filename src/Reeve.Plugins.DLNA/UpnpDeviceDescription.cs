using System.Xml.Linq;

namespace Reeve.Plugins.DLNA;

internal sealed record RendererDescription(
    string Udn,
    string FriendlyName,
    string AvTransportControlUrl,
    string RenderingControlControlUrl,
    string RenderingControlScpdUrl = "");

internal static class UpnpDeviceDescription
{
    private static readonly XNamespace D = "urn:schemas-upnp-org:device-1-0";
    private const string AvTransport = "urn:schemas-upnp-org:service:AVTransport:1";
    private const string RenderingControl = "urn:schemas-upnp-org:service:RenderingControl:1";

    public static bool TryParse(string xml, string baseUrl, out RendererDescription? description)
    {
        description = null;
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { return false; }

        var device = doc.Descendants(D + "device").FirstOrDefault(e =>
            (string?)e.Element(D + "deviceType") is { } t && t.Contains("MediaRenderer", StringComparison.OrdinalIgnoreCase))
            ?? doc.Descendants(D + "device").FirstOrDefault();
        if (device is null) return false;

        var udn = (string?)device.Element(D + "UDN");
        var name = (string?)device.Element(D + "friendlyName");
        if (string.IsNullOrWhiteSpace(udn) || string.IsNullOrWhiteSpace(name)) return false;

        var services = (device.Element(D + "serviceList")?.Elements(D + "service") ?? Enumerable.Empty<XElement>()).ToList();
        var av = services.FirstOrDefault(s => ServiceTypeIs(s, AvTransport));
        var rc = services.FirstOrDefault(s => ServiceTypeIs(s, RenderingControl));
        if (av is null) return false;

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var @base))
            return false;
        description = new RendererDescription(
            udn.Trim(), name.Trim(),
            Resolve(@base, (string?)av.Element(D + "controlURL")),
            rc is null ? "" : Resolve(@base, (string?)rc.Element(D + "controlURL")),
            rc is null ? "" : Resolve(@base, (string?)rc.Element(D + "SCPDURL")));
        return true;
    }

    private static bool ServiceTypeIs(XElement s, string type) =>
        string.Equals((string?)s.Element(D + "serviceType"), type, StringComparison.OrdinalIgnoreCase);

    private static string Resolve(Uri @base, string? relativeOrAbsolute) =>
        string.IsNullOrWhiteSpace(relativeOrAbsolute) ? "" : new Uri(@base, relativeOrAbsolute).ToString();
}
