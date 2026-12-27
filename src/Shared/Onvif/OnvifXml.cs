using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Reeve.Plugins.Shared.Onvif;

internal static class OnvifXml
{
    public const int MaxDocumentCharacters = 2 * 1024 * 1024;

    private const int DeepestElement = 64;

    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxDocumentCharacters,
    };

    public static XElement? Parse(string text)
    {
        try
        {
            if (IsTooDeep(text))
            {
                return null;
            }

            using var reader = XmlReader.Create(new StringReader(text), Settings);
            return XDocument.Load(reader).Root;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static bool IsTooDeep(string text)
    {
        using var reader = XmlReader.Create(new StringReader(text), Settings);
        while (reader.Read())
        {
            if (reader.Depth > DeepestElement)
            {
                return true;
            }
        }

        return false;
    }

    public static XElement? Child(this XElement? parent, string name) =>
        parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    public static IEnumerable<XElement> Children(this XElement? parent, string name) =>
        parent?.Elements().Where(e => e.Name.LocalName == name) ?? [];

    public static string? Text(this XElement? parent, string name) => parent.Child(name).Text();

    public static string? Text(this XElement? element) =>
        element?.Value.Trim() is { Length: > 0 } text ? text : null;

    public static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;

    public static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
