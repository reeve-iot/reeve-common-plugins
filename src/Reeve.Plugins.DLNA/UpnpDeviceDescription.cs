using System.Xml.Linq;

namespace Reeve.Plugins.DLNA;

internal sealed record RendererDescription(
    string Udn,
    string FriendlyName,
    string DescriptionUrl,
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
        if (DlnaXml.TryParse(xml) is not { } doc) return false;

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
        var avControl = Resolve(@base, (string?)av.Element(D + "controlURL"));
        if (avControl.Length == 0) return false;
        var rcControl = rc is null ? "" : Resolve(@base, (string?)rc.Element(D + "controlURL"));
        description = new RendererDescription(
            udn.Trim(), Cap(name.Trim(), MaxFriendlyNameLength),
            baseUrl,
            avControl,
            rcControl,
            rcControl.Length == 0 ? "" : Resolve(@base, (string?)rc!.Element(D + "SCPDURL")));
        return true;
    }

    internal const int MaxFriendlyNameLength = 256;

    private static string Cap(string value, int max) => value.Length > max ? value[..max] : value;

    private static bool ServiceTypeIs(XElement s, string type) =>
        string.Equals((string?)s.Element(D + "serviceType"), type, StringComparison.OrdinalIgnoreCase);

    // Only http(s) URLs are kept here. Whether they stay on the renderer's host is checked by DlnaHostGuard, which
    // may need DNS to tell that a hostname and an address are the same machine.
    private static string Resolve(Uri @base, string? relativeOrAbsolute)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolute)
            || !Uri.TryCreate(@base, relativeOrAbsolute.Trim(), out var resolved)
            || resolved.Scheme is not ("http" or "https"))
            return "";
        return resolved.ToString();
    }
}
