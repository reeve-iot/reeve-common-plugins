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

    public static XDocument? TryParse(string xml) => TryParse(() => XmlReader.Create(new StringReader(xml), Settings));

    public static XDocument? TryParse(byte[] xml) => TryParse(() => XmlReader.Create(new MemoryStream(xml, writable: false), Settings));

    private static XDocument? TryParse(Func<XmlReader> open)
    {
        try
        {
            if (IsNestedTooDeeply(open)) return null;
            using var reader = open();
            return XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static bool IsNestedTooDeeply(Func<XmlReader> open)
    {
        using var reader = open();
        while (reader.Read())
            if (reader.Depth > MaxDepth) return true;
        return false;
    }
}
