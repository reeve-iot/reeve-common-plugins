using System.Xml.Linq;

namespace Reeve.Plugins.Sonos;

internal sealed record SonosFavorite(string Title, string Uri, string Metadata, string ItemClass)
{
    internal const string FavoritesObjectId = "FV:2";
    internal const string AudioBookClass = "object.item.audioItem.audioBook";
    internal const int MaxFavorites = 100;

    private static readonly XNamespace Didl = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Upnp = "urn:schemas-upnp-org:metadata-1-0/upnp/";
    private static readonly XNamespace Rincon = "urn:schemas-rinconnetworks-com:metadata-1-0/";

    public bool PlaysDirectly =>
        SonosTrack.Classify(Uri) is SonosMusicSource.Radio or SonosMusicSource.LineIn || ItemClass == AudioBookClass;

    public static IReadOnlyList<SonosFavorite> Parse(string? browseResult)
    {
        if (SonosXml.TryParse(browseResult) is not { } doc) return [];

        var favorites = new List<SonosFavorite>();
        foreach (var item in doc.Descendants(Didl + "item").Take(MaxFavorites))
        {
            var title = ((string?)item.Element(Dc + "title"))?.Trim();
            var uri = ((string?)item.Element(Didl + "res"))?.Trim();
            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(uri)) continue;
            if (title.Length > SonosTrack.MaxTextLength) continue;

            var metadata = (string?)item.Element(Rincon + "resMD") ?? "";
            var itemClass = SonosXml.TryParse(metadata)?.Descendants(Upnp + "class").FirstOrDefault()?.Value.Trim() ?? "";
            favorites.Add(new SonosFavorite(title, uri, metadata, itemClass));
        }
        return favorites;
    }
}
