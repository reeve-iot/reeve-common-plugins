using System.Net;
using System.Net.Http;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.DLNA.Tests;

internal sealed class StubRendererNetwork : IHttpEgress
{
    private const string Description = """
        <root xmlns="urn:schemas-upnp-org:device-1-0"><device>
          <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
          <friendlyName>TV</friendlyName><UDN>uuid:tv</UDN>
          <serviceList>
            <service><serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType><controlURL>/av</controlURL></service>
          </serviceList>
        </device></root>
        """;

    private const string Playing = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><r><CurrentTransportState>PLAYING</CurrentTransportState></r></s:Body></s:Envelope>
        """;

    private volatile Func<CancellationToken, Task>? outage;

    public static RendererDescription Tv { get; } = new("uuid:tv", "TV", "http://192.0.2.50/av", RenderingControlControlUrl: "");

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
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(request.Method == HttpMethod.Get ? Description : Playing),
            };
        }
    }
}

internal sealed class HeldRequest
{
    private readonly TaskCompletionSource sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Sent => sent.Task.WaitAsync(TimeSpan.FromSeconds(30));

    public void Fail() => failed.TrySetException(new HttpRequestException("The connection was closed."));

    public Task WaitAsync(CancellationToken cancellationToken)
    {
        sent.TrySetResult();
        return failed.Task.WaitAsync(cancellationToken);
    }
}
