using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Xml.Linq;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Sonos.Tests;

internal sealed class FakeRoom(string uid, string name, string model, string host)
{
    public string Uid { get; } = uid;
    public string Name { get; set; } = name;
    public string Model { get; } = model;
    public string Host { get; set; } = host;
    public string? ReportedLocation { get; set; }
    public string? OutdatedView { get; set; }
    public List<FakeRoom> Satellites { get; } = [];
    public string Location => ReportedLocation ?? $"http://{Host}:1400/xml/device_description.xml";
    public Uri BaseUrl => new($"http://{Host}:1400/");
    public int Volume { get; set; } = 20;
    public bool Mute { get; set; }
    public bool Invisible { get; set; }
    public bool Unreachable { get; set; }
    public string TransportState { get; set; } = "STOPPED";
    public string TrackUri { get; set; } = "";
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    public string? StreamContent { get; set; }
    public string Duration { get; set; } = "0:00:00";
    public string Position { get; set; } = "0:00:00";
    public int Track { get; set; }
    public string PlayMode { get; set; } = "NORMAL";
    public (int Level, string PowerSource)? Battery { get; set; }

    public SonosSpeakerDescription Description => new(Uid, Name, Model, new Uri($"http://{Host}:1400"));
}

internal sealed record FakeFavorite(string Title, string Uri, string ItemClass);

internal sealed record ReceivedAction(string Uid, string Action, IReadOnlyDictionary<string, string> Args);

internal sealed class FakeHousehold : HttpMessageHandler, IHttpEgress
{
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Didl = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Upnp = "urn:schemas-upnp-org:metadata-1-0/upnp/";
    private static readonly XNamespace Rincon = "urn:schemas-rinconnetworks-com:metadata-1-0/";

    public List<FakeRoom> Rooms { get; } = [];
    public List<string[]> Groups { get; } = [];
    public List<FakeFavorite> Favorites { get; } = [];
    public ConcurrentQueue<ReceivedAction> Received { get; } = new();
    public ConcurrentQueue<Uri> Requested { get; } = new();
    public ConcurrentDictionary<string, string> UpnpErrors { get; } = new();
    public ConcurrentDictionary<string, TaskCompletionSource> Held { get; } = new();
    public bool ListCoordinatorLast { get; set; }

    private readonly Signal received = new();

    public Task WhenReceivedAsync(string action) => received.WhenAsync(() => Received.Any(a => a.Action == action));

    public FakeRoom Add(string uid, string name, string model = "Sonos One")
    {
        var room = new FakeRoom(uid, name, model, $"192.0.2.{10 + Rooms.Count}");
        Rooms.Add(room);
        Groups.Add([uid]);
        return room;
    }

    public void Group(params FakeRoom[] coordinatorFirst)
    {
        Groups.RemoveAll(g => g.Intersect(coordinatorFirst.Select(r => r.Uid)).Any());
        Groups.Add(coordinatorFirst.Select(r => r.Uid).ToArray());
    }

    public void Bond(FakeRoom room, FakeRoom satellite)
    {
        Groups.RemoveAll(g => g.Contains(satellite.Uid));
        room.Satellites.Add(satellite);
    }

    public IEnumerable<ReceivedAction> Commands =>
        Received.Where(a => !a.Action.StartsWith("Get", StringComparison.Ordinal) && a.Action != "Browse");

    public ConcurrentBag<TrackedClient> Clients { get; } = [];

    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
    {
        var client = new TrackedClient(this);
        Clients.Add(client);
        return client;
    }

    internal sealed class TrackedClient(HttpMessageHandler handler) : HttpClient(handler, disposeHandler: false)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var room = Rooms.FirstOrDefault(r => r.Host == uri.Host);
        Requested.Enqueue(uri);
        if (room is null || room.Unreachable) throw new HttpRequestException("connection refused");

        if (request.Method == HttpMethod.Get && Held.TryGetValue(room.Uid, out var unanswered)) await unanswered.Task.WaitAsync(cancellationToken);
        if (request.Method == HttpMethod.Get)
            return uri.AbsolutePath switch
            {
                "/xml/device_description.xml" => Xml(HttpStatusCode.OK, DescriptionOf(room)),
                "/status/batterystatus" when room.Battery is { } b => Xml(HttpStatusCode.OK, BatteryOf(b)),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request },
            };

        var body = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var call = body.Root!.Element(Soap + "Body")!.Elements().Single();
        var action = call.Name.LocalName;
        var args = call.Elements().ToDictionary(e => e.Name.LocalName, e => e.Value);
        Received.Enqueue(new ReceivedAction(room.Uid, action, args));
        received.Raise();
        if (Held.TryGetValue(action, out var hold)) await hold.Task.WaitAsync(cancellationToken);

        if (UpnpErrors.TryGetValue(action, out var code))
            return Xml(HttpStatusCode.InternalServerError, FaultOf(code));
        return Xml(HttpStatusCode.OK, ReplyOf(call.Name.Namespace, action, Answer(room, action, args)));

        HttpResponseMessage Xml(HttpStatusCode status, XNode content) => new(status)
        {
            RequestMessage = request,
            Content = new StringContent(content.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml"),
        };
    }

    private IEnumerable<(string Name, string Value)> Answer(FakeRoom room, string action, Dictionary<string, string> args)
    {
        switch (action)
        {
            case "GetZoneGroupState": return [("ZoneGroupState", room.OutdatedView ?? ZoneGroupState())];
            case "GetVolume": return [("CurrentVolume", room.Volume.ToString())];
            case "GetMute": return [("CurrentMute", room.Mute ? "1" : "0")];
            case "GetTransportInfo": return [("CurrentTransportState", room.TransportState)];
            case "GetTransportSettings": return [("PlayMode", room.PlayMode)];
            case "GetPositionInfo":
                return
                [
                    ("Track", room.Track.ToString()), ("TrackDuration", room.Duration), ("TrackMetaData", MetadataOf(room)),
                    ("TrackURI", room.TrackUri), ("RelTime", room.Position),
                ];
            case "Browse": return [("Result", FavoritesDidl())];
            case "SetVolume": room.Volume = int.Parse(args["DesiredVolume"]); return [];
            case "SetMute": room.Mute = args["DesiredMute"] == "1"; return [];
            case "Play": room.TransportState = "PLAYING"; return [];
            case "Pause": room.TransportState = "PAUSED_PLAYBACK"; return [];
            case "Stop": room.TransportState = "STOPPED"; return [];
            default: return [];
        }
    }

    public string ZoneGroupState() => new XElement("ZoneGroupState",
        new XElement("ZoneGroups", Groups.Select(group => new XElement("ZoneGroup",
            new XAttribute("Coordinator", group[0]), new XAttribute("ID", group[0] + ":1"),
            (ListCoordinatorLast ? group.Reverse() : group).Select(uid => Rooms.Single(r => r.Uid == uid)).Select(room => new XElement("ZoneGroupMember",
                new XAttribute("UUID", room.Uid),
                new XAttribute("Location", room.Location),
                new XAttribute("ZoneName", room.Name),
                room.Invisible ? new XAttribute("Invisible", "1") : null,
                room.Satellites.Select(s => new XElement("Satellite",
                    new XAttribute("UUID", s.Uid), new XAttribute("Location", s.Location),
                    new XAttribute("ZoneName", room.Name), new XAttribute("Invisible", "1")))))))),
        new XElement("VanishedDevices")).ToString(SaveOptions.DisableFormatting);

    private static string MetadataOf(FakeRoom room)
    {
        if (room.TrackUri.Length == 0) return "";
        if (room.TrackUri.StartsWith("x-rincon-stream:") || room.TrackUri.StartsWith("x-sonos-htastream:")) return "NOT_IMPLEMENTED";
        return new XElement(Didl + "DIDL-Lite", new XElement(Didl + "item",
            new XElement(Didl + "res", room.TrackUri),
            room.StreamContent is null ? null : new XElement(Rincon + "streamContent", room.StreamContent),
            room.Title is null ? null : new XElement(Dc + "title", room.Title),
            room.Artist is null ? null : new XElement(Dc + "creator", room.Artist),
            room.Album is null ? null : new XElement(Upnp + "album", room.Album))).ToString(SaveOptions.DisableFormatting);
    }

    private string FavoritesDidl() => new XElement(Didl + "DIDL-Lite", Favorites.Select((favorite, index) =>
        new XElement(Didl + "item", new XAttribute("id", $"FV:2/{index}"),
            new XElement(Dc + "title", favorite.Title),
            new XElement(Didl + "res", favorite.Uri),
            new XElement(Rincon + "resMD", MetadataOf(favorite))))).ToString(SaveOptions.DisableFormatting);

    public static string MetadataOf(FakeFavorite favorite) => new XElement(Didl + "DIDL-Lite", new XElement(Didl + "item",
        new XElement(Dc + "title", favorite.Title),
        new XElement(Upnp + "class", favorite.ItemClass))).ToString(SaveOptions.DisableFormatting);

    private static XElement DescriptionOf(FakeRoom room)
    {
        XNamespace d = "urn:schemas-upnp-org:device-1-0";
        return new XElement(d + "root", new XElement(d + "device",
            new XElement(d + "deviceType", "urn:schemas-upnp-org:device:ZonePlayer:1"),
            new XElement(d + "modelName", room.Model),
            new XElement(d + "UDN", "uuid:" + room.Uid),
            new XElement(d + "roomName", room.Name)));
    }

    private static XElement BatteryOf((int Level, string PowerSource) battery) => new("ZPSupportInfo",
        new XElement("LocalBatteryStatus",
            new XElement("Data", new XAttribute("name", "Health"), "GREEN"),
            new XElement("Data", new XAttribute("name", "Level"), battery.Level),
            new XElement("Data", new XAttribute("name", "PowerSource"), battery.PowerSource)));

    private static XElement ReplyOf(XNamespace service, string action, IEnumerable<(string Name, string Value)> values) =>
        new(Soap + "Envelope", new XElement(Soap + "Body",
            new XElement(service + (action + "Response"), values.Select(v => new XElement(v.Name, v.Value)))));

    private static XElement FaultOf(string code)
    {
        XNamespace control = "urn:schemas-upnp-org:control-1-0";
        return new XElement(Soap + "Envelope", new XElement(Soap + "Body", new XElement(Soap + "Fault",
            new XElement("faultcode", "s:Client"), new XElement("faultstring", "UPnPError"),
            new XElement("detail", new XElement(control + "UPnPError", new XElement(control + "errorCode", code))))));
    }
}
