using AwesomeAssertions;
using Reeve.Plugins.DLNA;
using Xunit;

namespace Reeve.Plugins.DLNA.Tests;

public class UpnpScpdTests
{
    private const string Scpd = """
    <scpd xmlns="urn:schemas-upnp-org:service-1-0">
      <serviceStateTable>
        <stateVariable><name>Volume</name><dataType>ui2</dataType>
          <allowedValueRange><minimum>0</minimum><maximum>16</maximum><step>1</step></allowedValueRange>
        </stateVariable>
        <stateVariable><name>Mute</name><dataType>boolean</dataType></stateVariable>
      </serviceStateTable>
    </scpd>
    """;

    [Fact]
    public void Parses_volume_maximum() => UpnpScpd.ParseVolumeMax(Scpd).Should().Be(16);

    [Fact]
    public void Returns_null_when_no_volume_range()
    {
        var noVol = Scpd.Replace("<name>Volume</name>", "<name>Brightness</name>");
        UpnpScpd.ParseVolumeMax(noVol).Should().BeNull();
    }

    [Fact]
    public void Returns_null_on_malformed_xml() => UpnpScpd.ParseVolumeMax("<not-xml").Should().BeNull();
}
