using System.Net;
using System.Text;
using System.Xml.Linq;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.RtspCamera.Tests;

internal sealed class FakeOnvifCamera : HttpMessageHandler
{
    private readonly List<(Uri Uri, XElement Envelope)> _requests = new();

    public System.Collections.Concurrent.ConcurrentDictionary<string, string> Overrides { get; } = new();

    public bool Unreachable { get; set; }

    public TaskCompletionSource? Hold { get; set; }

    public bool Absolute { get; set; }

    public Queue<string> Statuses { get; } = new();

    public IReadOnlyList<(Uri Uri, XElement Envelope)> Requests
    {
        get { lock (_requests) { return _requests.ToArray(); } }
    }

    public IEnumerable<(Uri Uri, XElement Envelope)> Calls(string operation)
        => Requests.Where(r => Operation(r.Envelope) == operation);

    public static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "onvif", name + ".xml"));

    private string Default(string operation) => (operation, Absolute) switch
    {
        ("GetNode", true) => "Absolute-GetNode",
        ("AbsoluteMove", true) => "Absolute-AbsoluteMove",
        ("AbsoluteMove", false) => "Fault-ActionNotSupported",
        ("GetStatus", true) => NextStatus(),
        _ => operation,
    };

    private string NextStatus()
    {
        lock (Statuses)
        {
            return Statuses.Count switch
            {
                0 => "Absolute-GetStatus-Idle",
                1 => Statuses.Peek(),
                _ => Statuses.Dequeue(),
            };
        }
    }

    public static string Operation(XElement envelope)
        => envelope.Elements().Single(e => e.Name.LocalName == "Body").Elements().First().Name.LocalName;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var envelope = XElement.Parse(await request.Content!.ReadAsStringAsync(ct));
        lock (_requests) { _requests.Add((request.RequestUri!, envelope)); }

        if (Hold is { } hold)
        {
            await hold.Task.WaitAsync(ct);
        }

        if (Unreachable)
        {
            throw new HttpRequestException("Connection refused");
        }

        var operation = Operation(envelope);
        var fixture = Overrides.TryGetValue(operation, out var name) ? name : Default(operation);
        return new HttpResponseMessage(fixture.StartsWith("Fault", StringComparison.Ordinal)
            ? HttpStatusCode.BadRequest
            : HttpStatusCode.OK)
        {
            Content = new StringContent(Fixture(fixture), Encoding.UTF8, "application/soap+xml"),
        };
    }
}

internal sealed class FakeHttpEgress(HttpMessageHandler handler) : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new(handler, disposeHandler: false);
}
