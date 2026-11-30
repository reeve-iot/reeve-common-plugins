using AwesomeAssertions;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class UpnpDeviceDescriptionTests
{
    private const string Xml = """
    <?xml version="1.0"?>
    <root xmlns="urn:schemas-upnp-org:device-1-0">
      <device>
        <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
        <friendlyName>Living Room TV</friendlyName>
        <UDN>uuid:4d696e69-DLNA-1234</UDN>
        <serviceList>
          <service>
            <serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>
            <controlURL>/AVTransport/control</controlURL>
            <eventSubURL>/AVTransport/event</eventSubURL>
          </service>
          <service>
            <serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType>
            <controlURL>/RenderingControl/control</controlURL>
            <eventSubURL>/RenderingControl/event</eventSubURL>
          </service>
        </serviceList>
      </device>
    </root>
    """;

    [Fact]
    public void Parses_udn_name_and_absolute_service_urls()
    {
        var ok = UpnpDeviceDescription.TryParse(Xml, baseUrl: "http://192.168.1.50:8200/rootDesc.xml", out var d);

        ok.Should().BeTrue();
        d!.Udn.Should().Be("uuid:4d696e69-DLNA-1234");
        d.FriendlyName.Should().Be("Living Room TV");
        d.AvTransportControlUrl.Should().Be("http://192.168.1.50:8200/AVTransport/control");
        d.RenderingControlControlUrl.Should().Be("http://192.168.1.50:8200/RenderingControl/control");
    }

    [Fact]
    public void Renderer_without_avtransport_is_rejected()
    {
        var noAv = Xml.Replace("urn:schemas-upnp-org:service:AVTransport:1", "urn:other");
        UpnpDeviceDescription.TryParse(noAv, "http://h/d.xml", out var d).Should().BeFalse();
        d.Should().BeNull();
    }

    [Fact]
    public void Absolute_control_url_in_xml_is_kept_verbatim()
    {
        var abs = Xml.Replace("/AVTransport/control", "http://192.168.1.50:9999/ctrl");
        UpnpDeviceDescription.TryParse(abs, "http://192.168.1.50:8200/rootDesc.xml", out var d).Should().BeTrue();
        d!.AvTransportControlUrl.Should().Be("http://192.168.1.50:9999/ctrl");
    }

    [Fact]
    public void Malformed_base_url_returns_false_not_throws()
    {
        UpnpDeviceDescription.TryParse(Xml, baseUrl: "not a url", out var d).Should().BeFalse();
        d.Should().BeNull();
    }

    [Fact]
    public void Renderer_without_rendering_control_parses_with_empty_rc_urls()
    {
        var noRc = Xml.Replace("urn:schemas-upnp-org:service:RenderingControl:1", "urn:other");
        UpnpDeviceDescription.TryParse(noRc, "http://192.168.1.50:8200/rootDesc.xml", out var d).Should().BeTrue();
        d!.AvTransportControlUrl.Should().Be("http://192.168.1.50:8200/AVTransport/control");
        d.RenderingControlControlUrl.Should().BeEmpty();
    }
}
