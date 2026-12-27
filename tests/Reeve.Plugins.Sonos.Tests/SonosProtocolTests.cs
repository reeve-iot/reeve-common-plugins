using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.Sonos.Tests;

public sealed class SonosProtocolTests
{
    private static readonly Uri DescriptionUrl = new("http://192.0.2.10:1400/xml/device_description.xml");

    private static string Description(string deviceType, string udn, string room) => $"""
        <root xmlns="urn:schemas-upnp-org:device-1-0"><device>
          <deviceType>{deviceType}</deviceType><modelName>Sonos Arc</modelName>
          <UDN>{udn}</UDN><roomName>{room}</roomName>
          <deviceList><device><deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType><UDN>uuid:RINCON_1_MR</UDN></device></deviceList>
        </device></root>
        """;

    [Fact]
    public void A_zone_player_description_gives_uid_room_model_and_base_url()
    {
        var parsed = SonosSpeakerDescription.TryParse(
            Description("urn:schemas-upnp-org:device:ZonePlayer:1", "uuid:RINCON_1", "Living Room"), DescriptionUrl);

        parsed.Should().Be(new SonosSpeakerDescription("RINCON_1", "Living Room", "Sonos Arc", new Uri("http://192.0.2.10:1400")));
    }

    [Theory]
    [InlineData("urn:schemas-upnp-org:device:MediaRenderer:1", "uuid:RINCON_1", "Living Room")]
    [InlineData("urn:schemas-upnp-org:device:ZonePlayer:1", "RINCON_1", "Living Room")]
    [InlineData("urn:schemas-upnp-org:device:ZonePlayer:1", "uuid:", "Living Room")]
    [InlineData("urn:schemas-upnp-org:device:ZonePlayer:1", "uuid:RINCON_", "Living Room")]
    [InlineData("urn:schemas-upnp-org:device:ZonePlayer:1", "uuid:4d696e69-444c-164e", "Living Room")]
    [InlineData("urn:schemas-upnp-org:device:ZonePlayer:1", "uuid:RINCON_1/../2", "Living Room")]
    [InlineData("urn:schemas-upnp-org:device:ZonePlayer:1", "uuid:RINCON_123456789012345678901234567890123456789012345678901234567890", "Living Room")]
    [InlineData("urn:schemas-upnp-org:device:ZonePlayer:1", "uuid:RINCON_1", "")]
    public void A_description_that_is_not_a_complete_zone_player_is_rejected(string deviceType, string udn, string room)
    {
        SonosSpeakerDescription.TryParse(Description(deviceType, udn, room), DescriptionUrl).Should().BeNull();
    }

    [Fact]
    public void A_description_with_a_document_type_declaration_expands_no_entity()
    {
        var xml = """<!DOCTYPE root [<!ENTITY room "Injected">]>"""
            + Description("urn:schemas-upnp-org:device:ZonePlayer:1", "uuid:RINCON_1", "&room;");

        SonosSpeakerDescription.TryParse(xml, DescriptionUrl).Should().BeNull();
    }

    [Fact]
    public void The_zone_group_state_gives_groups_members_and_where_they_are()
    {
        var topology = SonosTopology.TryParse("""
            <ZoneGroupState><ZoneGroups>
              <ZoneGroup Coordinator="RINCON_1" ID="RINCON_1:7">
                <ZoneGroupMember UUID="RINCON_2" Location="http://192.0.2.11:1400/xml/device_description.xml" ZoneName="Kitchen"/>
                <ZoneGroupMember UUID="RINCON_1" Location="http://192.0.2.10:1400/xml/device_description.xml" ZoneName="Living Room">
                  <Satellite UUID="RINCON_9" Location="http://192.0.2.19:1400/xml/device_description.xml" ZoneName="Living Room" Invisible="1"/>
                </ZoneGroupMember>
                <ZoneGroupMember UUID="RINCON_3" Location="http://192.0.2.12:1400/xml/device_description.xml" ZoneName="Living Room" Invisible="1"/>
              </ZoneGroup>
              <ZoneGroup Coordinator="RINCON_4" ID="RINCON_4:1">
                <ZoneGroupMember UUID="RINCON_4" Location="http://192.0.2.13:1400/xml/device_description.xml" ZoneName="Office"/>
              </ZoneGroup>
            </ZoneGroups><VanishedDevices/></ZoneGroupState>
            """)!;

        var group = topology.GroupOf("RINCON_2")!;
        group.CoordinatorUid.Should().Be("RINCON_1");
        group.Coordinator!.Address.BaseUrl.Should().Be(new Uri("http://192.0.2.10:1400"));
        group.VisibleMembersCoordinatorFirst().Select(m => m.ZoneName).Should().Equal("Living Room", "Kitchen");
        topology.VisibleMembers.Select(m => m.Uid).Should().BeEquivalentTo("RINCON_1", "RINCON_2", "RINCON_4");
        topology.GroupOf("RINCON_9").Should().BeNull("a satellite is not a member of its own");
    }

    [Theory]
    [InlineData("https://192.0.2.10:1443/xml/device_description.xml")]
    [InlineData("http://192.0.2.10:1400/other.xml")]
    [InlineData("file:///etc/passwd")]
    [InlineData("http://192.0.2.10:8080/xml/device_description.xml")]
    [InlineData("http://192.0.2.10/xml/device_description.xml")]
    [InlineData("http://user@192.0.2.10:1400/xml/device_description.xml")]
    [InlineData("http://speaker.example:1400/xml/device_description.xml")]
    [InlineData("http://[2001:db8::1]:1400/xml/device_description.xml")]
    [InlineData("http://127.0.0.1:1400/xml/device_description.xml")]
    [InlineData("http://127.99.0.7:1400/xml/device_description.xml")]
    [InlineData("http://169.254.169.254:1400/xml/device_description.xml")]
    [InlineData("http://0.0.0.0:1400/xml/device_description.xml")]
    [InlineData("http://239.255.255.250:1400/xml/device_description.xml")]
    [InlineData("http://255.255.255.255:1400/xml/device_description.xml")]
    [InlineData("http://2130706433:1400/xml/device_description.xml")]
    [InlineData("")]
    public void A_member_whose_location_is_not_a_speaker_description_has_no_address(string location)
    {
        var topology = SonosTopology.TryParse($"""
            <ZoneGroupState><ZoneGroups><ZoneGroup Coordinator="RINCON_1" ID="x">
              <ZoneGroupMember UUID="RINCON_1" Location="{location}" ZoneName="Office"/>
            </ZoneGroup></ZoneGroups></ZoneGroupState>
            """)!;

        topology.GroupOf("RINCON_1")!.Coordinator!.Address.BaseUrl.Should().BeNull();
    }

    [Theory]
    [InlineData("not xml")]
    [InlineData("")]
    [InlineData(null)]
    public void Something_that_is_not_a_zone_group_state_is_rejected(string? text)
    {
        SonosTopology.TryParse(text).Should().BeNull();
    }

    [Theory]
    [InlineData("192.0.2.50", "http://192.0.2.50:1400/xml/device_description.xml")]
    [InlineData("192.0.2.50:1400", "http://192.0.2.50:1400/xml/device_description.xml")]
    [InlineData("speaker.example", "http://speaker.example:1400/xml/device_description.xml")]
    [InlineData("[2001:db8::1]", "http://[2001:db8::1]:1400/xml/device_description.xml")]
    public void A_static_speaker_is_reached_on_the_sonos_port(string entry, string expected)
    {
        SonosDiscovery.StaticLocation(entry).Location.Should().Be(new Uri(expected));
    }

    [Theory]
    [InlineData("010.0.0.1")]
    [InlineData("0x7f.1")]
    [InlineData("192.0.2.50/path")]
    [InlineData("user@192.0.2.50")]
    [InlineData("http://192.0.2.50")]
    [InlineData("192.0.2.50?x=1")]
    [InlineData("192.0.2.050")]
    [InlineData("192.0.2.08")]
    [InlineData("192.0.2.256")]
    [InlineData("010.0.0.1.")]
    [InlineData("192.0.2.0x32.")]
    [InlineData("192.0.2")]
    [InlineData("3221226034")]
    [InlineData("\uFF11\uFF19\uFF12.0.2.50")]
    [InlineData("192.0.2.50:")]
    [InlineData("192.0.2.50:0")]
    [InlineData("192.0.2.50:1500")]
    [InlineData("2001:db8::1")]
    [InlineData("-speaker")]
    public void A_static_speaker_that_is_not_a_plain_address_is_refused(string entry)
    {
        SonosDiscovery.StaticLocation(entry).Should().Match<(Uri? Location, string? Problem)>(r => r.Location == null && r.Problem != null);
    }

    [Fact]
    public void Xml_nested_deeper_than_any_speaker_sends_is_rejected()
    {
        var nested = string.Concat(Enumerable.Repeat("<a>", 1000)) + string.Concat(Enumerable.Repeat("</a>", 1000));

        SonosTopology.TryParse(nested).Should().BeNull();
    }

    [Fact]
    public void A_search_answer_is_kept_only_when_it_announces_a_description_on_its_own_address()
    {
        var locations = SonosDiscovery.SelectLocations(
        [
            ("http://192.0.2.10:1400/xml/device_description.xml", "192.0.2.10"),
            ("http://192.0.2.10:1400/xml/device_description.xml", "192.0.2.10"),
            ("http://192.0.2.99:1400/xml/device_description.xml", "192.0.2.11"),
            ("http://192.0.2.12:1400/admin", "192.0.2.12"),
            ("http://192.0.2.15:8080/xml/device_description.xml", "192.0.2.15"),
            ("http://127.0.0.1:1400/xml/device_description.xml", "127.0.0.1"),
            ("http://speaker.example:1400/xml/device_description.xml", "192.0.2.13"),
            (null, "192.0.2.14"),
        ]);

        locations.Should().Equal(new Uri("http://192.0.2.10:1400/xml/device_description.xml"));
    }

    [Theory]
    [InlineData("0:03:45", 225d)]
    [InlineData("1:02:05", 3725d)]
    [InlineData("0:00:10.750", 10d)]
    [InlineData("NOT_IMPLEMENTED", null)]
    [InlineData("", null)]
    [InlineData("0:75:00", null)]
    [InlineData("-0:01:00", null)]
    [InlineData("12", null)]
    public void A_upnp_time_is_read_as_whole_seconds_or_not_at_all(string text, double? expected)
    {
        SonosTrack.ParseTimeSpan(text).Should().Be(expected);
    }

    [Fact]
    public void A_battery_status_without_battery_data_is_no_battery()
    {
        SonosBattery.TryParse("<ZPSupportInfo><ZPInfo/></ZPSupportInfo>").Should().BeNull();
        SonosBattery.TryParse("<html>Error 404</html>").Should().BeNull();
    }

    [Fact]
    public void A_battery_level_outside_a_percentage_is_absent()
    {
        var battery = SonosBattery.TryParse("""
            <ZPSupportInfo><LocalBatteryStatus><Data name="Level">250</Data><Data name="PowerSource">BATTERY</Data></LocalBatteryStatus></ZPSupportInfo>
            """)!;

        battery.Level.Should().BeNull();
        battery.Charging.Should().BeFalse();
    }

    [Fact]
    public void A_favourite_without_a_title_or_an_address_is_left_out()
    {
        var favorites = SonosFavorite.Parse("""
            <DIDL-Lite xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:upnp="urn:schemas-upnp-org:metadata-1-0/upnp/"
                       xmlns:r="urn:schemas-rinconnetworks-com:metadata-1-0/" xmlns="urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/">
              <item id="FV:2/1"><dc:title>Radio Paradise</dc:title><res>x-sonosapi-stream:s13606</res>
                <r:resMD>&lt;DIDL-Lite xmlns:upnp="urn:schemas-upnp-org:metadata-1-0/upnp/" xmlns="urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/"&gt;&lt;item&gt;&lt;upnp:class&gt;object.item.audioItem.audioBroadcast&lt;/upnp:class&gt;&lt;/item&gt;&lt;/DIDL-Lite&gt;</r:resMD></item>
              <item id="FV:2/2"><dc:title>No address</dc:title></item>
              <item id="FV:2/3"><res>x-sonosapi-stream:s1</res></item>
            </DIDL-Lite>
            """);

        favorites.Should().ContainSingle().Which.Should().Match<SonosFavorite>(f =>
            f.Title == "Radio Paradise" && f.Uri == "x-sonosapi-stream:s13606"
            && f.ItemClass == "object.item.audioItem.audioBroadcast" && f.PlaysDirectly);
    }

    [Theory]
    [InlineData("224.0.0.1", "a multicast address")]
    [InlineData("239.255.255.250", "a multicast address")]
    [InlineData("[ff02::c]", "a multicast address")]
    [InlineData("255.255.255.255", "a broadcast address")]
    [InlineData("0.0.0.0", "an unspecified address")]
    [InlineData("[::]", "an unspecified address")]
    [InlineData("127.0.0.1", "a loopback address")]
    [InlineData("[::1]", "a loopback address")]
    [InlineData("localhost", "a loopback address")]
    [InlineData("Speaker.LocalHost.", "a loopback address")]
    [InlineData("169.254.10.1", "a link-local address")]
    public void A_static_speaker_at_an_address_no_speaker_has_is_refused_by_name(string entry, string kind)
    {
        SonosDiscovery.StaticLocation(entry).Should().Be(((Uri?)null, kind));
    }
}
