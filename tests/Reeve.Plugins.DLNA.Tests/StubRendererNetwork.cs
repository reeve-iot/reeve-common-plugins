using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.DLNA.Tests;

internal sealed class StubRendererNetwork : IHttpEgress
{
    private const string DescriptionTemplate = """
        <root xmlns="urn:schemas-upnp-org:device-1-0"><device>
          <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
          <friendlyName>TV</friendlyName><UDN>UDN_VALUE</UDN>
          <serviceList>
            <service><serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType><controlURL>/av</controlURL></service>
          </serviceList>
        </device></root>
        """;

    private const string VolumeUpTo50 = """
        <scpd><stateVariable><name>Volume</name><allowedValueRange><maximum>50</maximum></allowedValueRange></stateVariable></scpd>
        """;

    private const string Playing = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><r><CurrentTransportState>PLAYING</CurrentTransportState><CurrentVolume>25</CurrentVolume></r></s:Body></s:Envelope>
        """;

    private readonly ConcurrentQueue<string> actions = new();
    private int descriptionReads;
    private int volumeRangeReads;

    private volatile Func<CancellationToken, Task>? outage;

    public static RendererDescription Tv { get; } = new("uuid:tv", "TV", "http://192.0.2.50/desc.xml", "http://192.0.2.50/av", RenderingControlControlUrl: "");

    public static RendererDescription TvWithVolume { get; } =
        Tv with { RenderingControlControlUrl = "http://192.0.2.50/rc", RenderingControlScpdUrl = "http://192.0.2.50/rc.xml" };

    public string Udn { get; set; } = "uuid:tv";

    public ConcurrentDictionary<string, string?> UdnAt { get; } = new();

    public Func<string, string> Description { get; set; } = xml => xml;

    public HttpStatusCode DescriptionStatus { get; set; } = HttpStatusCode.OK;

    public string? HangingPath { get; set; }

    public ConcurrentDictionary<string, HeldRequest> Held { get; } = new();

    public bool VolumeRangeUnreachable { get; set; }

    public HttpStatusCode CommandStatus { get; set; } = HttpStatusCode.OK;

    public HttpStatusCode VolumeRangeStatus { get; set; } = HttpStatusCode.OK;

    public IReadOnlyCollection<string> Actions => actions;

    public ConcurrentQueue<string> CommandedHosts { get; } = new();

    public int DescriptionReads => Volatile.Read(ref descriptionReads);

    public int VolumeRangeReads => Volatile.Read(ref volumeRangeReads);

    public void SwitchOff() => outage = _ => throw new HttpRequestException("The renderer is off.");

    public void SwitchOn() => outage = null;

    public HeldRequest HoldNextRequests()
    {
        var held = new HeldRequest();
        outage = held.WaitAsync;
        return held;
    }

    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new(new Handler(this));

    private sealed class Handler(StubRendererNetwork network) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (network.outage is { } outage) await outage(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            var forRange = path == "/rc.xml";
            if (path == "/desc.xml") Interlocked.Increment(ref network.descriptionReads);
            if (forRange) Interlocked.Increment(ref network.volumeRangeReads);
            if (network.Held.TryGetValue(path, out var held)) await held.WaitAsync(cancellationToken);
            if (path == network.HangingPath) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (network.UdnAt.GetValueOrDefault(request.RequestUri.Host, network.Udn) is not { } udn)
                throw new HttpRequestException("Nothing answers there.");
            if (forRange && network.VolumeRangeUnreachable) throw new HttpRequestException("The connection was closed.");
            var status = HttpStatusCode.OK;
            if (request.Content is { } content)
            {
                var action = request.Headers.GetValues("SOAPACTION").Single().Trim('"').Split('#')[1];
                if (!action.StartsWith("Get", StringComparison.Ordinal))
                {
                    status = network.CommandStatus;
                    network.actions.Enqueue(await content.ReadAsStringAsync(cancellationToken));
                    network.CommandedHosts.Enqueue(request.RequestUri.Host);
                }
            }

            return new HttpResponseMessage(forRange ? network.VolumeRangeStatus
                : request.Method == HttpMethod.Get ? network.DescriptionStatus : status)
            {
                RequestMessage = request,
                Content = new StringContent(request.Method == HttpMethod.Post ? Playing
                    : forRange ? VolumeUpTo50
                    : network.Description(DescriptionTemplate.Replace("UDN_VALUE", udn, StringComparison.Ordinal))),
            };
        }
    }
}

internal sealed class HeldRequest
{
    private readonly TaskCompletionSource sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Sent => sent.Task.WaitAsync(TimeSpan.FromSeconds(30));

    public void Pass() => failed.TrySetResult();

    public void Fail() => failed.TrySetException(new HttpRequestException("The connection was closed."));

    public Task WaitAsync(CancellationToken cancellationToken)
    {
        sent.TrySetResult();
        return failed.Task.WaitAsync(cancellationToken);
    }
}
