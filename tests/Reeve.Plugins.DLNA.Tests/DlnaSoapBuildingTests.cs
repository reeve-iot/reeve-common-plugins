using AwesomeAssertions;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class DlnaSoapBuildingTests
{
    [Fact]
    public void Builds_a_SetVolume_envelope_with_instance_and_args()
    {
        var (body, action) = DlnaSoap.BuildAction(
            DlnaService.RenderingControl, "SetVolume",
            ("InstanceID", "0"), ("Channel", "Master"), ("DesiredVolume", "37"));

        action.Should().Be("\"urn:schemas-upnp-org:service:RenderingControl:1#SetVolume\"");
        body.Should().Contain("<u:SetVolume xmlns:u=\"urn:schemas-upnp-org:service:RenderingControl:1\">");
        body.Should().Contain("<InstanceID>0</InstanceID>");
        body.Should().Contain("<DesiredVolume>37</DesiredVolume>");
        body.Should().Contain("s:Envelope");
    }

    [Fact]
    public void Parses_GetVolume_response_currentvolume()
    {
        const string resp = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body>
          <u:GetVolumeResponse xmlns:u="urn:schemas-upnp-org:service:RenderingControl:1">
            <CurrentVolume>42</CurrentVolume>
          </u:GetVolumeResponse>
        </s:Body></s:Envelope>
        """;
        DlnaSoap.ReadResponseValue(resp, "CurrentVolume").Should().Be("42");
    }

    [Fact]
    public void Parses_GetTransportInfo_state()
    {
        const string resp = """
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body>
          <u:GetTransportInfoResponse xmlns:u="urn:schemas-upnp-org:service:AVTransport:1">
            <CurrentTransportState>PLAYING</CurrentTransportState>
          </u:GetTransportInfoResponse>
        </s:Body></s:Envelope>
        """;
        DlnaSoap.ReadResponseValue(resp, "CurrentTransportState").Should().Be("PLAYING");
    }

    [Fact]
    public void ParseDidlLite_reads_title_and_artist_from_track_metadata()
    {
        const string didl = """
        <DIDL-Lite xmlns="urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:upnp="urn:schemas-upnp-org:metadata-1-0/upnp/">
          <item><dc:title>Song A</dc:title><upnp:artist>Band B</upnp:artist></item>
        </DIDL-Lite>
        """;
        var meta = DlnaSoap.ParseDidlLite(didl);
        meta.Title.Should().Be("Song A");
        meta.Artist.Should().Be("Band B");
    }

    [Theory]
    [InlineData("0:03:21", 201)]
    [InlineData("00:01:05", 65)]
    [InlineData("1:00:00", 3600)]
    public void Parses_upnp_duration_to_seconds(string upnp, int seconds)
    {
        DlnaSoap.ParseUpnpDuration(upnp).Should().Be(seconds);
    }

    [Fact]
    public void ParseDidlLite_preserves_ampersand_in_title()
    {
        const string didl =
            "<DIDL-Lite><item>" +
            "<dc:title xmlns:dc=\"http://purl.org/dc/elements/1.1/\">Simon &amp; Garfunkel</dc:title>" +
            "</item></DIDL-Lite>";
        DlnaSoap.ParseDidlLite(didl).Title.Should().Be("Simon & Garfunkel");
    }

    [Theory]
    [InlineData("0:03:21.500", 201.5)]
    [InlineData("-1:30:00")]
    [InlineData("0:60:00")]
    [InlineData("NOT_IMPLEMENTED")]
    [InlineData("")]
    [InlineData("1 day, 0:00:00")]
    public void ParseUpnpDuration_handles_fractional_and_rejects_bad_inputs(string upnp, double? expected = null)
    {
        DlnaSoap.ParseUpnpDuration(upnp).Should().Be(expected);
    }
}
