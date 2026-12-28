using System.Net;
using System.Net.Http;
using System.Text;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaSoapInvokeTests
{
    private static System.Net.Http.HttpClient Client()
    {
        var host = new FakePluginHostServices();
        var egress = host.TryGet<IHttpEgress>();
        return egress?.CreateHttpClient(new PluginHttpClientOptions())
               ?? new System.Net.Http.HttpClient();
    }

    [Fact]
    public async Task GetVolume_round_trips_against_the_fake_renderer()
    {
        await using var renderer = new MockUpnpRenderer { Volume = 55 };
        var invoker = new DlnaSoapInvoker(Client());

        var resp = await invoker.InvokeAsync(
            $"http://127.0.0.1:{renderer.Port}/RenderingControl/control",
            DlnaService.RenderingControl, "GetVolume",
            default, ("InstanceID", "0"), ("Channel", "Master"));

        DlnaSoap.ReadResponseValue(resp, "CurrentVolume").Should().Be("55");
    }

    [Fact]
    public async Task Play_sends_the_correct_soapaction()
    {
        await using var renderer = new MockUpnpRenderer();
        var invoker = new DlnaSoapInvoker(Client());

        await invoker.InvokeAsync(
            $"http://127.0.0.1:{renderer.Port}/AVTransport/control",
            DlnaService.AvTransport, "Play", default, ("InstanceID", "0"), ("Speed", "1"));

        renderer.ReceivedActions.Should().Contain(a => a.Contains("AVTransport:1#Play"));
    }

    private static string Fault(string error) =>
        "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><s:Fault><faultcode>s:Client</faultcode>"
        + "<faultstring>UPnPError</faultstring><detail><UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\">"
        + error + "</UPnPError></detail></s:Fault></s:Body></s:Envelope>";

    private static async Task<HttpRequestException> RefusedAsync(HttpStatusCode status, string body, string? charset = null)
    {
        var invoker = new DlnaSoapInvoker(new HttpClient(new Answering(status, body, charset)));
        var act = () => invoker.InvokeAsync("http://192.0.2.50/av", DlnaService.AvTransport, "Next", default, ("InstanceID", "0"));
        var refused = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        refused.StatusCode.Should().Be(status);
        return refused;
    }

    [Theory]
    [InlineData("<errorCode>701</errorCode><errorDescription>Transition not available</errorDescription>",
        "The renderer refused Next: Transition not available (UPnP error 701).")]
    [InlineData("<errorCode>701</errorCode><errorDescription>Not\r\n now.\t\u0085</errorDescription>",
        "The renderer refused Next: Not now (UPnP error 701).")]
    [InlineData("<errorCode>701</errorCode>", "The renderer refused Next with UPnP error 701.")]
    [InlineData("<errorCode>soon</errorCode>", "The renderer answered Next with HTTP 500.")]
    public async Task A_refused_action_says_what_the_renderer_said(string error, string message)
    {
        var refused = await RefusedAsync(HttpStatusCode.InternalServerError, Fault(error));

        refused.Message.Should().Be(message);
    }

    [Fact]
    public async Task A_long_description_of_a_refusal_is_cut()
    {
        var refused = await RefusedAsync(HttpStatusCode.InternalServerError,
            Fault($"<errorCode>501</errorCode><errorDescription>{new string('x', 5000)}</errorDescription>"));

        refused.Message.Should().Contain(new string('x', DlnaRefusal.MaxDescriptionLength))
            .And.NotContain(new string('x', DlnaRefusal.MaxDescriptionLength + 1));
        refused.Message.Length.Should().BeLessThan(500);
    }

    [Fact]
    public async Task A_description_is_cut_between_characters_and_loses_format_characters()
    {
        var kept = new string('x', DlnaRefusal.MaxDescriptionLength - 1);

        var refused = await RefusedAsync(HttpStatusCode.InternalServerError,
            Fault($"<errorCode>501</errorCode><errorDescription>\u202E{kept}\U0001F4FA tail</errorDescription>"));

        refused.Message.Should().Be($"The renderer refused Next: {kept} (UPnP error 501).");
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("UTF_8")]
    [InlineData("no-such-charset")]
    public async Task A_fault_with_an_unknown_charset_still_says_why(string charset)
    {
        var refused = await RefusedAsync(HttpStatusCode.InternalServerError,
            Fault("<errorCode>701</errorCode><errorDescription>Transition not available</errorDescription>"), charset);

        refused.Message.Should().Be("The renderer refused Next: Transition not available (UPnP error 701).");
    }

    [Fact]
    public async Task A_fault_that_cannot_be_decoded_names_the_HTTP_status()
    {
        var refused = await RefusedAsync(HttpStatusCode.InternalServerError,
            "<?xml version=\"1.0\" encoding=\"no-such-encoding\"?>" + Fault("<errorCode>701</errorCode>"), "utf8");

        refused.Message.Should().Be("The renderer answered Next with HTTP 500.");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "Internal Server Error", 0)]
    [InlineData(HttpStatusCode.InternalServerError, "<errorCode>701</errorCode>", 2_000_000)]
    [InlineData(HttpStatusCode.NotFound, "", 0)]
    public async Task A_refusal_without_a_usable_fault_names_the_HTTP_status(HttpStatusCode status, string body, int padding)
    {
        var refused = await RefusedAsync(status, padding == 0 ? body : $"<a>{body}{new string(' ', padding)}x</a>");

        refused.Message.Should().Be($"The renderer answered Next with HTTP {(int)status}.");
    }

    private sealed class Answering(HttpStatusCode status, string body, string? charset) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            content.Headers.TryAddWithoutValidation("Content-Type", charset is null ? "text/xml" : $"text/xml; charset={charset}");
            return Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request, Content = content });
        }
    }
}
