using AwesomeAssertions;
using NSubstitute;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaHardeningTests
{
    private const string Description = """
    <?xml version="1.0"?>
    <root xmlns="urn:schemas-upnp-org:device-1-0">
      <device>
        <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
        <friendlyName>Living Room TV</friendlyName>
        <UDN>uuid:4d696e69-DLNA-1234</UDN>
        <serviceList>
          <service>
            <serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>
            <controlURL>AV_CONTROL</controlURL>
          </service>
          <service>
            <serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType>
            <controlURL>RC_CONTROL</controlURL>
            <SCPDURL>RC_SCPD</SCPDURL>
          </service>
        </serviceList>
      </device>
    </root>
    """;

    private const string Base = "http://192.168.1.50:8200/rootDesc.xml";

    private static string Desc(string av = "/av", string rc = "/rc", string scpd = "/rc.xml") =>
        Description.Replace("AV_CONTROL", av).Replace("RC_CONTROL", rc).Replace("RC_SCPD", scpd);

    // tv.lan is 192.168.1.50; everything else is unknown to this resolver.
    private static readonly DlnaHostGuard Guard = new(
        (host, _) => Task.FromResult(host == "tv.lan" ? new[] { System.Net.IPAddress.Parse("192.168.1.50") } : []),
        TimeSpan.FromSeconds(1));

    private static async Task<RendererDescription?> ParseAndConfineAsync(string xml, string baseUrl = Base)
    {
        if (!UpnpDeviceDescription.TryParse(xml, baseUrl, out var parsed) || parsed is null) return null;
        return await Guard.ConfineAsync(parsed, baseUrl, CancellationToken.None);
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://127.0.0.1:8080/admin")]
    [InlineData("//10.0.0.1/x")]
    [InlineData("file:///etc/passwd")]
    [InlineData("http://unknown.lan/av")]
    public async Task A_transport_control_url_on_another_host_rejects_the_renderer(string av)
    {
        (await ParseAndConfineAsync(Desc(av: av))).Should().BeNull();
    }

    [Fact]
    public async Task Rendering_control_urls_on_another_host_are_dropped()
    {
        var d = await ParseAndConfineAsync(Desc(rc: "http://10.0.0.1/rc", scpd: "http://10.0.0.1/rc.xml"));

        d!.AvTransportControlUrl.Should().Be("http://192.168.1.50:8200/av");
        d.RenderingControlControlUrl.Should().BeEmpty();
        d.RenderingControlScpdUrl.Should().BeEmpty();
    }

    [Fact]
    public async Task A_scpd_url_on_another_host_is_dropped()
    {
        var d = await ParseAndConfineAsync(Desc(scpd: "http://10.0.0.1/rc.xml"));

        d!.RenderingControlControlUrl.Should().Be("http://192.168.1.50:8200/rc");
        d.RenderingControlScpdUrl.Should().BeEmpty();
    }

    [Fact]
    public async Task A_renderer_described_by_hostname_may_name_its_control_urls_by_address()
    {
        var d = await ParseAndConfineAsync(Desc(av: "http://192.168.1.50:49153/av", rc: "http://192.168.1.50:49153/rc"),
            "http://tv.lan:49152/desc.xml");

        d!.AvTransportControlUrl.Should().Be("http://192.168.1.50:49153/av");
        d.RenderingControlControlUrl.Should().Be("http://192.168.1.50:49153/rc");
    }

    [Fact]
    public async Task A_renderer_described_by_address_may_name_its_control_urls_by_hostname()
    {
        var d = await ParseAndConfineAsync(Desc(av: "http://tv.lan:49153/av"));

        d!.AvTransportControlUrl.Should().Be("http://tv.lan:49153/av");
    }

    [Fact]
    public async Task A_resolver_that_fails_or_hangs_counts_as_another_host()
    {
        var hanging = new DlnaHostGuard(
            async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return []; }, TimeSpan.FromMilliseconds(100));
        var failing = new DlnaHostGuard((_, _) => throw new System.Net.Sockets.SocketException(), TimeSpan.FromSeconds(1));
        var origin = new Uri("http://tv.lan/desc.xml");
        var candidate = new Uri("http://192.168.1.50/av");

        (await hanging.SameHostAsync(origin, candidate, CancellationToken.None)).Should().BeFalse();
        (await failing.SameHostAsync(origin, candidate, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_response_redirected_to_another_host_is_refused()
    {
        var requested = new Uri("http://192.168.1.50:8200/desc.xml");
        using var redirected = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            RequestMessage = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "http://169.254.169.254/latest"),
        };
        using var sameHost = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            RequestMessage = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "http://192.168.1.50:9000/other.xml"),
        };

        var refuse = () => Guard.EnsureNotRedirectedAwayAsync(redirected, requested, CancellationToken.None);
        var accept = () => Guard.EnsureNotRedirectedAwayAsync(sameHost, requested, CancellationToken.None);

        await refuse.Should().ThrowAsync<System.Net.Http.HttpRequestException>();
        await accept.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Discovery_ignores_a_description_fetched_through_a_redirect_to_another_host()
    {
        var handler = new RedirectingHandler(Desc());
        using var http = new System.Net.Http.HttpClient(handler);
        var host = NSubstitute.Substitute.For<Reeve.PluginAbstractions.IPluginHostServices>();
        host.Logger.Returns(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var discovery = new DlnaDiscoveryService(host, http, _ => Task.FromResult<IReadOnlyList<string>>([]), Guard);

        (await discovery.ResolveAsync(Base, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public void One_responder_can_announce_only_a_few_locations()
    {
        var flood = Enumerable.Range(0, 50).Select(i => ((string?)$"http://192.168.1.66:{1000 + i}/d.xml", (string?)"192.168.1.66"));
        var real = new[] { ((string?)"http://192.168.1.50:8200/d.xml", (string?)"192.168.1.50") };

        var selected = DlnaDiscoveryService.SelectLocations(flood.Concat(real));

        selected.Should().HaveCount(DlnaDiscoveryService.MaxLocationsPerResponder + 1);
        selected.Should().Contain("http://192.168.1.50:8200/d.xml");
    }

    private sealed class RedirectingHandler(string body) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // What an auto-following handler leaves behind: the request now names the host it was redirected to.
            request.RequestUri = new Uri("http://10.0.0.9/desc.xml");
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new System.Net.Http.StringContent(body),
            });
        }
    }

    [Fact]
    public void Entity_expansion_in_a_description_is_not_performed()
    {
        const string bomb = """
        <?xml version="1.0"?>
        <!DOCTYPE root [
          <!ENTITY a "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa">
          <!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;">
          <!ENTITY c "&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;">
          <!ENTITY d "&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;">
        ]>
        <root xmlns="urn:schemas-upnp-org:device-1-0"><device><friendlyName>&d;</friendlyName></device></root>
        """;

        DlnaXml.TryParse(bomb).Should().BeNull();
        UpnpDeviceDescription.TryParse(bomb, Base, out _).Should().BeFalse();
    }

    [Fact]
    public void A_doctype_without_entity_references_still_parses()
    {
        var withDoctype = Desc().Replace("<?xml version=\"1.0\"?>", "<?xml version=\"1.0\"?><!DOCTYPE root>");

        UpnpDeviceDescription.TryParse(withDoctype, Base, out var d).Should().BeTrue();
        d!.FriendlyName.Should().Be("Living Room TV");
    }

    [Fact]
    public void Entity_expansion_in_escaped_track_metadata_is_not_performed()
    {
        var didl = System.Net.WebUtility.HtmlEncode(
            "<!DOCTYPE x [<!ENTITY a \"" + new string('a', 1000) + "\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\">]>"
            + "<DIDL-Lite><item><title>&b;</title></item></DIDL-Lite>");

        DlnaSoap.ParseDidlLite(didl).Title.Should().BeNull();
    }

    [Fact]
    public void Track_title_and_artist_are_capped()
    {
        var didl = $"<DIDL-Lite xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\"><item><dc:title>{new string('t', 5000)}</dc:title><upnp:artist>{new string('a', 5000)}</upnp:artist></item></DIDL-Lite>";

        var meta = DlnaSoap.ParseDidlLite(didl);

        meta.Title.Should().HaveLength(DlnaSoap.MaxMetadataLength);
        meta.Artist.Should().HaveLength(DlnaSoap.MaxMetadataLength);
    }

    [Fact]
    public void Documents_nested_deeper_than_any_renderer_sends_are_refused()
    {
        var nesting = string.Concat(Enumerable.Repeat("<a>", 1000)) + string.Concat(Enumerable.Repeat("</a>", 1000));
        var description = Desc().Replace("</device>", nesting + "</device>");
        var scpd = $"<scpd>{nesting}<stateVariable><name>Volume</name><maximum>30</maximum></stateVariable></scpd>";
        var didl = $"<DIDL-Lite><item>{nesting}<title>Song</title></item></DIDL-Lite>";
        var reply = $"<Envelope>{nesting}<CurrentVolume>3</CurrentVolume></Envelope>";

        UpnpDeviceDescription.TryParse(description, Base, out _).Should().BeFalse();
        UpnpScpd.ParseVolumeMax(scpd).Should().BeNull();
        DlnaSoap.ParseDidlLite(didl).Title.Should().BeNull();
        DlnaSoap.ParseDidlLite(System.Net.WebUtility.HtmlEncode(didl)).Title.Should().BeNull();
        DlnaSoap.ReadResponseValue(reply, "CurrentVolume").Should().BeNull();
    }

    [Fact]
    public void Oversized_documents_are_refused()
    {
        var huge = "<a>" + new string('x', (int)DlnaXml.MaxCharactersInDocument + 10) + "</a>";

        DlnaXml.TryParse(huge).Should().BeNull();
    }

    [Theory]
    [InlineData("http://192.168.1.50:8200/desc.xml", "192.168.1.50", true)]
    [InlineData("http://192.168.1.50:8200/desc.xml", "::ffff:192.168.1.50", true)]
    [InlineData("http://192.168.1.50:8200/desc.xml", null, true)]
    [InlineData("http://169.254.169.254/latest", "192.168.1.66", false)]
    [InlineData("http://127.0.0.1:8080/desc.xml", "192.168.1.66", false)]
    [InlineData("http://renderer.local/desc.xml", "192.168.1.66", false)]
    [InlineData("ftp://192.168.1.66/desc.xml", "192.168.1.66", false)]
    [InlineData("not a url", "192.168.1.66", false)]
    public void Ssdp_location_must_be_on_the_responder_address(string location, string? responder, bool accepted)
    {
        DlnaDiscoveryService.LocationMatchesResponder(location, responder).Should().Be(accepted);
    }
}
