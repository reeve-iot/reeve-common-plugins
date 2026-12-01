using AwesomeAssertions;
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

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://127.0.0.1:8080/admin")]
    [InlineData("//10.0.0.1/x")]
    [InlineData("file:///etc/passwd")]
    public void A_transport_control_url_on_another_host_rejects_the_renderer(string av)
    {
        UpnpDeviceDescription.TryParse(Desc(av: av), Base, out var d).Should().BeFalse();
        d.Should().BeNull();
    }

    [Fact]
    public void Rendering_control_urls_on_another_host_are_dropped()
    {
        UpnpDeviceDescription.TryParse(Desc(rc: "http://10.0.0.1/rc", scpd: "http://10.0.0.1/rc.xml"), Base, out var d)
            .Should().BeTrue();
        d!.RenderingControlControlUrl.Should().BeEmpty();
        d.RenderingControlScpdUrl.Should().BeEmpty();
    }

    [Fact]
    public void A_scpd_url_on_another_host_is_dropped()
    {
        UpnpDeviceDescription.TryParse(Desc(scpd: "http://10.0.0.1/rc.xml"), Base, out var d).Should().BeTrue();
        d!.RenderingControlControlUrl.Should().Be("http://192.168.1.50:8200/rc");
        d.RenderingControlScpdUrl.Should().BeEmpty();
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
