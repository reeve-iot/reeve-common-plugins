using System.Xml;
using System.Xml.Linq;

namespace Reeve.Plugins.DLNA;

/// <summary>
/// Parses XML that renderers send (device descriptions, SCPDs, SOAP replies, DIDL-Lite). Any host that answers SSDP
/// can serve these, so DTDs are ignored (no entity can expand, nothing external is resolved) and the document size
/// and nesting depth are capped.
/// </summary>
internal static class DlnaXml
{
    internal const long MaxCharactersInDocument = 1024 * 1024;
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

    public static XDocument? TryParse(string xml)
    {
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
}
