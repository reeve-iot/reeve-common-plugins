using System.Globalization;
using System.Xml.Linq;

namespace Reeve.Plugins.Sonos;

internal enum SonosMusicSource { None, Library, Radio, WebFile, LineIn, Tv, AirPlay, SpotifyConnect, Unknown }

internal sealed record SonosTrack(
    string Uri, string? Title, string? Artist, string? Album,
    double? PositionSeconds, double? DurationSeconds, int? QueuePosition)
{
    internal const int MaxTextLength = 512;

    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Upnp = "urn:schemas-upnp-org:metadata-1-0/upnp/";
    private static readonly XNamespace Rincon = "urn:schemas-rinconnetworks-com:metadata-1-0/";

    public static SonosMusicSource Classify(string uri)
    {
        if (uri.Length == 0) return SonosMusicSource.None;
        if (Starts("x-file-cifs:")) return SonosMusicSource.Library;
        if (Starts("x-rincon-mp3radio:") || Starts("x-sonosapi-stream:") || Starts("x-sonosapi-radio:")
            || Starts("x-sonosapi-hls:") || Starts("x-sonos-http:sonos") || Starts("aac:") || Starts("hls-radio:"))
            return SonosMusicSource.Radio;
        if (Starts("http:") || Starts("https:")) return SonosMusicSource.WebFile;
        if (Starts("x-rincon-stream:")) return SonosMusicSource.LineIn;
        if (Starts("x-sonos-htastream:")) return SonosMusicSource.Tv;
        if (Starts("x-sonos-vli:"))
        {
            if (uri.Contains(",airplay:", StringComparison.Ordinal)) return SonosMusicSource.AirPlay;
            if (uri.Contains(",spotify:", StringComparison.Ordinal)) return SonosMusicSource.SpotifyConnect;
        }
        return SonosMusicSource.Unknown;

        bool Starts(string prefix) => uri.StartsWith(prefix, StringComparison.Ordinal);
    }

    public static SonosTrack FromPositionInfo(SonosSoapReply reply)
    {
        var uri = reply.Value("TrackURI") ?? "";
        var durationText = reply.Value("TrackDuration");
        string? title = null, artist = null, album = null;

        if (SonosXml.TryParse(reply.Value("TrackMetaData")) is { } metadata)
        {
            if (durationText == "0:00:00")
                (title, artist, album) = ReadRadio(metadata, uri);

            if (string.IsNullOrEmpty(artist))
            {
                var metadataTitle = metadata.Descendants(Dc + "title").FirstOrDefault()?.Value;
                if (TitleRepeatsUri(metadataTitle, uri)) metadataTitle = null;
                title = NonEmpty(title) ?? metadataTitle;
                artist = metadata.Descendants(Dc + "creator").FirstOrDefault()?.Value;
                album = NonEmpty(album) ?? metadata.Descendants(Upnp + "album").FirstOrDefault()?.Value;
            }
        }

        return new SonosTrack(uri, Clean(title), Clean(artist), Clean(album),
            ParseTimeSpan(reply.Value("RelTime")), ParseTimeSpan(durationText),
            int.TryParse(reply.Value("Track"), NumberStyles.None, CultureInfo.InvariantCulture, out var track) && track > 0 ? track : null);
    }

    private static (string? Title, string? Artist, string? Album) ReadRadio(XDocument metadata, string uri)
    {
        var content = metadata.Descendants(Rincon + "streamContent").FirstOrDefault()?.Value ?? "";

        if (content.Contains("TYPE=SNG|", StringComparison.Ordinal))
        {
            var tags = content.Split('|')
                .Select(part => part.Split(' ', 2))
                .Where(pair => pair.Length == 2)
                .GroupBy(pair => pair[0], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last()[1], StringComparer.Ordinal);
            return (tags.GetValueOrDefault("TITLE"), tags.GetValueOrDefault("ARTIST"), tags.GetValueOrDefault("ALBUM"));
        }

        var separator = content.IndexOf(" - ", StringComparison.Ordinal);
        if (separator > -1)
            return (content[(separator + 3)..].Trim(), content[..separator].Trim(), null);

        var title = metadata.Descendants(Dc + "title").FirstOrDefault()?.Value;
        return (TitleRepeatsUri(title, uri) ? content : title, null, null);
    }

    private static bool TitleRepeatsUri(string? title, string uri)
    {
        if (string.IsNullOrEmpty(title)) return false;
        var source = Classify(uri);
        if (source == SonosMusicSource.Library) return false;

        if (source == SonosMusicSource.WebFile && System.Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
        {
            var fileName = System.Uri.UnescapeDataString(parsed.AbsolutePath[(parsed.AbsolutePath.LastIndexOf('/') + 1)..]);
            var dot = fileName.LastIndexOf('.');
            if (dot > -1 && dot < fileName.Length - 1 && fileName[..dot].Contains(title, StringComparison.Ordinal))
                return false;
        }

        return uri.Contains(title, StringComparison.Ordinal)
            || System.Uri.UnescapeDataString(uri).Contains(title, StringComparison.Ordinal);
    }

    internal static double? ParseTimeSpan(string? value)
    {
        if (string.IsNullOrEmpty(value) || value == "NOT_IMPLEMENTED") return null;
        var parts = value.Split(':');
        if (parts.Length != 3) return null;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours)) return null;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes > 59) return null;
        if (!double.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) || seconds >= 60) return null;
        return Math.Floor(hours * 3600d + minutes * 60d + seconds);
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? Clean(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        return trimmed.Length > MaxTextLength ? trimmed[..MaxTextLength] : trimmed;
    }
}
