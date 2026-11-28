using System.Xml.Linq;

namespace Reeve.Plugins.DLNA;

internal static class UpnpScpd
{
    public static int? ParseVolumeMax(string scpdXml)
    {
        XDocument doc;
        try { doc = XDocument.Parse(scpdXml); }
        catch (System.Xml.XmlException) { return null; }

        foreach (var sv in doc.Descendants().Where(e => e.Name.LocalName == "stateVariable"))
        {
            var name = sv.Elements().FirstOrDefault(c => c.Name.LocalName == "name")?.Value;
            if (!string.Equals(name, "Volume", StringComparison.Ordinal)) continue;
            var max = sv.Descendants().FirstOrDefault(e => e.Name.LocalName == "maximum")?.Value;
            return int.TryParse(max, out var m) && m > 0 ? m : null;
        }
        return null;
    }
}
