using System.Xml;
using System.Xml.Linq;

namespace Reeve.Plugins.Sonos;

internal static class SonosXml
{
    internal const long MaxCharactersInDocument = 4 * 1024 * 1024;
    internal const int MaxDepth = 64;

    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        MaxCharactersInDocument = MaxCharactersInDocument,
        MaxCharactersFromEntities = 1024,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
    };

    public static XDocument? TryParse(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            if (IsNestedTooDeeply(xml)) return null;
            using var reader = XmlReader.Create(new StringReader(xml), Settings);
            return XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static bool IsNestedTooDeeply(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), Settings);
        while (reader.Read())
            if (reader.Depth > MaxDepth) return true;
        return false;
    }

    public static string? Text(XContainer parent, string localName) =>
        parent.Descendants().FirstOrDefault(e => e.Name.LocalName == localName)?.Value;
}
