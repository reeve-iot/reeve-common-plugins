using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Xml.Linq;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.DenonAvr.Tests;

internal sealed record ReceivedRequest(string Method, int Port, string PathAndQuery, string? Body);

internal abstract class FakeReceiver : HttpMessageHandler, IHttpEgress
{
    private readonly ConcurrentQueue<ReceivedRequest> requests = new();
    private readonly List<(Func<ReceivedRequest, bool> Match, TaskCompletionSource Seen)> waiters = [];

    public IReadOnlyList<ReceivedRequest> Requests => requests.ToArray();

    public bool Unreachable { get; set; }

    public Func<ReceivedRequest, CancellationToken, Task<HttpResponseMessage?>>? Intercept { get; set; }

    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new(this, disposeHandler: false);

    public void ForgetRequests() => requests.Clear();

    public Task NextRequestAsync(Func<ReceivedRequest, bool> match)
    {
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (waiters) waiters.Add((match, seen));
        return seen.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    protected abstract string? Answer(ReceivedRequest request);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Unreachable) throw new HttpRequestException("Connection refused");
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var received = new ReceivedRequest(
            request.Method.Method, request.RequestUri!.Port, Uri.UnescapeDataString(request.RequestUri.PathAndQuery), body);
        requests.Enqueue(received);
        lock (waiters)
        {
            foreach (var waiter in waiters.Where(w => w.Match(received)).ToArray())
            {
                waiter.Seen.TrySetResult();
                waiters.Remove(waiter);
            }
        }

        if (Intercept is { } intercept && await intercept(received, cancellationToken) is { } intercepted) return intercepted;
        var answer = Answer(received);
        return answer is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request }
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(answer, Encoding.UTF8, "text/xml"),
            };
    }

    protected static IReadOnlyList<string> CommandsOf(string body) =>
        XDocument.Parse(body).Root!.Elements("cmd").Select(c => c.Value.Trim()).ToArray();
}

internal sealed class RecordedReceiver(string model, int port) : FakeReceiver
{
    private static readonly string[] RecordedCommandOrder =
    [
        "GetAllZonePowerStatus", "GetAutoStandby", "GetDimmer", "GetECO", "GetAllZoneSource", "GetRenameSource",
        "GetDeletedSource", "GetSurroundModeStatus", "GetToneControl", "GetAllZoneVolume", "GetAllZoneMuteStatus",
    ];

    private string? Recorded(string name)
    {
        var suffix = port == 8080 ? "-8080" : "";
        var path = Path.Combine(AppContext.BaseDirectory, "Recorded", $"{model}-{name}{suffix}.xml");
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    protected override string? Answer(ReceivedRequest request)
    {
        if (request.Port != port) throw new HttpRequestException("Connection refused");
        var path = request.PathAndQuery.Split('?')[0];
        if (path.StartsWith("/goform/formiPhoneApp", StringComparison.Ordinal) || path == "/NetAudio/index.put.asp") return "";
        if (path != "/goform/AppCommand.xml")
            return Recorded(Path.GetFileNameWithoutExtension(path));

        var commands = CommandsOf(request.Body!);
        if (commands is ["GetFriendlyName"]) return Recorded("AppCommand-setup");
        if (Recorded("AppCommand-update") is not { } update) return null;
        if (XDocument.Parse(update).Root is not { Name.LocalName: "rx" } recorded) return update;
        var answers = recorded.Elements().ToArray();
        return new XElement("rx", commands.Select(c => answers[Array.IndexOf(RecordedCommandOrder, c)])).ToString();
    }
}

internal sealed class ScriptedReceiver : FakeReceiver
{
    public bool On { get; set; } = true;

    public bool Zone2On { get; set; }

    public string Source { get; set; } = "BD";

    public string Volume { get; set; } = "-35.0";

    public string? Muted { get; set; } = "off";

    public string Zone2Source { get; set; } = "CD";

    public string Zone2Volume { get; set; } = "-50";

    public string Zone2Muted { get; set; } = "off";

    public Func<string, bool> Ignores { get; set; } = _ => false;

    public int ReadBacks => Requests.Count(IsReadBack);

    public static bool IsReadBack(ReceivedRequest request) =>
        request.Body is { } body && body.Contains("GetAllZonePowerStatus", StringComparison.Ordinal)
        && !body.Contains("GetSurroundModeStatus", StringComparison.Ordinal);

    public static bool IsSoundModeRead(ReceivedRequest request) =>
        request.Body is { } body && body.Contains("GetSurroundModeStatus", StringComparison.Ordinal)
        && !body.Contains("GetAllZoneVolume", StringComparison.Ordinal);

    public string SoundMode { get; set; } = "Stereo";

    public HashSet<string> IgnoredSoundModes { get; } = [];

    private string? soundModeAfterNextRead;

    public void ReportOnNextRead(string soundMode) => soundModeAfterNextRead = soundMode;

    public bool HasZone2 { get; set; } = true;

    public string BluRayName { get; set; } = "Projector";

    public string NetworkFunction { get; set; } = "NETWORK";

    public string ModelName { get; set; } = "AVR-X2700H";

    public string MacAddress { get; set; } = "0005CD000001";

    protected override string? Answer(ReceivedRequest request)
    {
        if (request.Port != 8080) throw new HttpRequestException("Connection refused");
        var path = request.PathAndQuery.Split('?')[0];
        if (path == "/goform/Deviceinfo.xml")
            return $"<Device_Info><CommApiVers>0301</CommApiVers><ModelName>{ModelName}</ModelName><MacAddress>{MacAddress}</MacAddress>"
                + Capabilities(0) + Capabilities(1) + "</Device_Info>";
        if (path.StartsWith("/goform/formiPhoneApp", StringComparison.Ordinal))
        {
            if (!Ignores(request.PathAndQuery)) Apply(request.PathAndQuery);
            return "";
        }
        if (path != "/goform/AppCommand.xml") return null;
        var commands = CommandsOf(request.Body!);
        var answer = new XElement("rx", commands.Select(Command)).ToString();
        if (IsSoundModeRead(request)) SoundMode = Interlocked.Exchange(ref soundModeAfterNextRead, null) ?? SoundMode;
        return answer;
    }

    private void Apply(string pathAndQuery)
    {
        var value = pathAndQuery.Split('?')[1];
        var second = value.StartsWith("2+", StringComparison.Ordinal) || value.StartsWith("Z2", StringComparison.Ordinal);
        if (pathAndQuery.Contains("Power.xml", StringComparison.Ordinal))
        {
            if (second) Zone2On = value.EndsWith("On", StringComparison.Ordinal);
            else On = value.EndsWith("On", StringComparison.Ordinal);
        }
        else if (pathAndQuery.Contains("Volume.xml", StringComparison.Ordinal))
        {
            if (second) Zone2Volume = value[2..];
            else Volume = value[2..];
        }
        else if (pathAndQuery.Contains("Mute.xml", StringComparison.Ordinal))
        {
            if (second) Zone2Muted = value.EndsWith("On", StringComparison.Ordinal) ? "on" : "off";
            else Muted = value.EndsWith("On", StringComparison.Ordinal) ? "on" : "off";
        }
        else if (second) Zone2Source = value[2..];
        else if (value.StartsWith("SI", StringComparison.Ordinal)) Source = value[2..];

        var parts = pathAndQuery.Split("?MS");
        if (parts.Length == 2 && !IgnoredSoundModes.Contains(parts[1])) SoundMode = parts[1];
    }

    private string Capabilities(int zone) =>
        $"<DeviceZoneCapabilities><Zone><No>{zone}</No></Zone><InputSource><List>"
        + "<Source><FuncName>Blu-ray</FuncName><DefaultName>Blu-ray</DefaultName></Source>"
        + "<Source><FuncName>CD</FuncName><DefaultName>CD</DefaultName></Source>"
        + $"<Source><FuncName>{NetworkFunction}</FuncName><DefaultName>HEOS Music</DefaultName></Source>"
        + "</List></InputSource></DeviceZoneCapabilities>";

    private XElement Command(string name) => name switch
    {
        "GetFriendlyName" => Cmd(new XElement("friendlyname", "Cinema")),
        "GetAllZonePowerStatus" => Zones(On ? "ON" : "OFF", Zone2On ? "ON" : "OFF"),
        "GetAllZoneSource" => Zones(new XElement("source", Source), new XElement("source", Zone2Source)),
        "GetAllZoneVolume" => Zones(new XElement("volume", Volume), new XElement("volume", Zone2Volume)),
        "GetAllZoneMuteStatus" => Zones(Muted ?? "", Zone2Muted),
        "GetSurroundModeStatus" => Cmd(new XElement("surround", SoundMode)),
        "GetRenameSource" => Cmd(new XElement("functionrename",
            new XElement("list", new XElement("name", "Blu-ray"), new XElement("rename", BluRayName + "  ")),
            new XElement("list", new XElement("name", "CD"), new XElement("rename", "CD        ")))),
        "GetDeletedSource" => Cmd(new XElement("functiondelete",
            new XElement("list", new XElement("FuncName", "CD"), new XElement("use", "1")))),
        _ => new XElement("error", "2"),
    };

    private XElement Zones(object main, object second) => HasZone2
        ? Cmd(new XElement("zone1", main), new XElement("zone2", second))
        : Cmd(new XElement("zone1", main));

    private static XElement Cmd(params object[] content) => new("cmd", content);
}
