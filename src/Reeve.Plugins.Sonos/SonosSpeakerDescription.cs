using System.Diagnostics.CodeAnalysis;
using System.Xml.Linq;

namespace Reeve.Plugins.Sonos;

internal sealed record SonosSpeakerDescription(string Uid, string RoomName, string ModelName, Uri BaseUrl)
{
    internal const string DescriptionPath = "/xml/device_description.xml";
    internal const string ZonePlayerDeviceType = "urn:schemas-upnp-org:device:ZonePlayer:1";
    internal const int MaxNameLength = 256;
    private const string UidPrefix = "RINCON_";
    private const int MaxUidLength = 64;

    private static readonly XNamespace D = "urn:schemas-upnp-org:device-1-0";

    public static SonosSpeakerDescription? TryParse(string xml, Uri descriptionUrl)
    {
        if (SonosXml.TryParse(xml) is not { } doc) return null;

        var device = doc.Root?.Element(D + "device");
        if (device is null) return null;
        if (((string?)device.Element(D + "deviceType"))?.Trim() != ZonePlayerDeviceType) return null;

        var udn = ((string?)device.Element(D + "UDN"))?.Trim();
        if (udn is null || !udn.StartsWith("uuid:", StringComparison.Ordinal)) return null;
        var uid = udn["uuid:".Length..];
        if (!IsUid(uid)) return null;

        var room = ((string?)device.Element(D + "roomName"))?.Trim();
        if (string.IsNullOrEmpty(room)) return null;

        var model = ((string?)device.Element(D + "modelName"))?.Trim() ?? "";
        return new SonosSpeakerDescription(
            uid, Cap(room), Cap(model), new Uri(descriptionUrl.GetLeftPart(UriPartial.Authority)));
    }

    public static bool IsUid([NotNullWhen(true)] string? value) =>
        value is not null && value.Length > UidPrefix.Length && value.Length <= MaxUidLength
        && value.StartsWith(UidPrefix, StringComparison.Ordinal) && value.Skip(UidPrefix.Length).All(char.IsAsciiLetterOrDigit);

    private static string Cap(string value) => value.Length > MaxNameLength ? value[..MaxNameLength] : value;
}
