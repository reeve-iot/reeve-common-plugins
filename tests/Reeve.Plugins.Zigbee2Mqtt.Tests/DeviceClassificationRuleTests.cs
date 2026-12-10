using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class DeviceClassificationRuleTests
{
    private const string State = """{"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF"}""";
    private const string LocalTemperature = """{"type":"numeric","property":"local_temperature","access":1}""";
    private const string HeatingSetpoint = """{"type":"numeric","property":"current_heating_setpoint","access":7}""";

    private static TypedDiscoveredDevice? Parse(string entry)
    {
        using var document = JsonDocument.Parse(entry);
        return Zigbee2MqttPlugin.ParseTypedDiscoveredDevice(document.RootElement);
    }

    private static TypedDiscoveredDevice ParseExposes(string exposes) =>
        Parse("""{"ieee_address":"0x01","friendly_name":"node","type":"EndDevice","definition":{"model":"m","exposes":[""" + exposes + "]}}")!;

    [Theory]
    [InlineData("""{"type":"numeric","property":"brightness","access":7,"value_max":254}""", typeof(DiscoveredLightDevice))]
    [InlineData("""{"type":"numeric","property":"color_temp","access":7}""", typeof(DiscoveredLightDevice))]
    [InlineData("""{"type":"composite","name":"color_xy","property":"color","access":7,"features":[{"type":"numeric","property":"x","access":7},{"type":"numeric","property":"y","access":7}]}""", typeof(DiscoveredLightDevice))]
    [InlineData("""{"type":"numeric","property":"brightness","access":7},""" + LocalTemperature + "," + HeatingSetpoint, typeof(DiscoveredLightDevice))]
    [InlineData(LocalTemperature + """,{"type":"numeric","property":"occupied_heating_setpoint","access":7}""", typeof(DiscoveredClimateDevice))]
    [InlineData(LocalTemperature + "," + HeatingSetpoint + """,{"type":"numeric","property":"position","access":7}""", typeof(DiscoveredClimateDevice))]
    [InlineData("""{"type":"enum","property":"state","access":7,"values":["cleaning","docked"]}""", typeof(DiscoveredVacuumDevice))]
    [InlineData("""{"type":"enum","property":"state","access":7,"values":["OPEN","CLOSE"]}""", typeof(DiscoveredValveDevice))]
    [InlineData("""{"type":"enum","property":"state","access":7,"values":["OPEN","CLOSE","STOP"]},{"type":"numeric","property":"position","access":7}""", typeof(DiscoveredCoverDevice))]
    [InlineData("""{"type":"numeric","property":"position","access":7},""" + LocalTemperature, typeof(DiscoveredUnknownDevice))]
    [InlineData("""{"type":"binary","property":"alarm","access":7,"value_on":true,"value_off":false}""", typeof(DiscoveredSirenDevice))]
    [InlineData("""{"type":"composite","name":"warning","property":"warning","access":2,"features":[{"type":"enum","property":"mode","access":2,"values":["stop","burglar"]},{"type":"enum","property":"level","access":2,"values":["low","high"]}]}""", typeof(DiscoveredSirenDevice))]
    [InlineData("""{"type":"enum","property":"lock_state","access":1,"values":["locked","unlocked"]}""", typeof(DiscoveredLockDevice))]
    [InlineData(State + """,{"type":"enum","property":"fan_mode","access":7,"values":["low","high"]}""", typeof(DiscoveredFanDevice))]
    [InlineData(State + """,{"type":"numeric","property":"temperature","access":7},{"type":"binary","property":"away_mode","access":7},""" + LocalTemperature, typeof(DiscoveredWaterHeaterDevice))]
    [InlineData(State + """,{"type":"numeric","property":"temperature","access":7},{"type":"enum","property":"operation_mode","access":7,"values":["eco"]},{"type":"numeric","property":"humidity","access":1}""", typeof(DiscoveredSwitchDevice))]
    [InlineData(State + """,{"type":"numeric","property":"target_humidity","access":7}""", typeof(DiscoveredHumidifierDevice))]
    [InlineData(State + """,{"type":"numeric","property":"target_humidity","access":7},""" + LocalTemperature, typeof(DiscoveredSwitchDevice))]
    [InlineData("""{"type":"enum","property":"media_state","access":1,"values":["playing"]}""", typeof(DiscoveredMediaPlayerDevice))]
    [InlineData("""{"type":"binary","property":"smoke","access":1}""", typeof(DiscoveredSmokeCoDetectorDevice))]
    [InlineData("""{"type":"binary","property":"carbon_monoxide","access":1}""", typeof(DiscoveredSmokeCoDetectorDevice))]
    [InlineData("""{"type":"binary","property":"gas","access":1}""", typeof(DiscoveredGasDetectorDevice))]
    [InlineData(State + """,{"type":"numeric","property":"power","access":1}""", typeof(DiscoveredOutletDevice))]
    [InlineData("""{"type":"binary","name":"state","property":"state_l1","endpoint":"l1","access":7}""", typeof(DiscoveredSwitchDevice))]
    [InlineData("""{"type":"numeric","property":"temperature","access":1}""", typeof(DiscoveredSensorDevice))]
    [InlineData("""{"type":"binary","property":"contact","access":1}""", typeof(DiscoveredSensorDevice))]
    [InlineData("""{"type":"enum","property":"action","access":1,"values":["single"]},{"type":"numeric","property":"temperature","access":1}""", typeof(DiscoveredSensorDevice))]
    [InlineData("""{"type":"enum","property":"arm_mode","access":7,"values":["arm_away"]}""", typeof(DiscoveredAlarmControlPanelDevice))]
    [InlineData("""{"type":"enum","property":"action","access":1,"values":["single"]}""", typeof(DiscoveredSceneControllerDevice))]
    [InlineData("""{"type":"text","property":"mystery","access":1}""", typeof(DiscoveredUnknownDevice))]
    [InlineData("", typeof(DiscoveredUnknownDevice))]
    [InlineData(LocalTemperature + "," + HeatingSetpoint + """,{"type":"enum","property":"state","access":7,"values":["cleaning","docked"]}""", typeof(DiscoveredClimateDevice))]
    [InlineData("""{"type":"enum","property":"state","access":7,"values":["cleaning","OPEN","CLOSE"]}""", typeof(DiscoveredVacuumDevice))]
    [InlineData("""{"type":"numeric","property":"position","access":7},{"type":"binary","property":"alarm","access":7}""", typeof(DiscoveredCoverDevice))]
    [InlineData("""{"type":"binary","property":"alarm","access":7},{"type":"enum","property":"lock_state","access":1,"values":["locked"]}""", typeof(DiscoveredSirenDevice))]
    [InlineData("""{"type":"enum","property":"lock_state","access":1,"values":["locked"]},{"type":"enum","property":"fan_mode","access":7,"values":["low"]}""", typeof(DiscoveredLockDevice))]
    [InlineData(State + """,{"type":"enum","property":"fan_mode","access":7,"values":["low"]},{"type":"numeric","property":"temperature","access":7},{"type":"binary","property":"away_mode","access":7}""", typeof(DiscoveredFanDevice))]
    [InlineData(State + """,{"type":"numeric","property":"target_humidity","access":7},{"type":"enum","property":"media_state","access":1,"values":["playing"]}""", typeof(DiscoveredHumidifierDevice))]
    [InlineData("""{"type":"enum","property":"media_state","access":1,"values":["playing"]},{"type":"binary","property":"smoke","access":1}""", typeof(DiscoveredMediaPlayerDevice))]
    [InlineData(State + """,{"type":"binary","property":"gas","access":1},{"type":"numeric","property":"power","access":1}""", typeof(DiscoveredGasDetectorDevice))]
    [InlineData("""{"type":"numeric","property":"temperature","access":1},{"type":"enum","property":"arm_mode","access":7,"values":["arm_away"]}""", typeof(DiscoveredSensorDevice))]
    public void Each_expose_set_is_classified_by_the_first_rule_it_matches(string exposes, Type expected)
    {
        ParseExposes(exposes).Should().BeOfType(expected);
    }

    [Fact]
    public void A_coordinator_entry_is_a_coordinator_with_the_features_it_reports()
    {
        var device = Parse("""{"ieee_address":" 0x00 ","friendly_name":" Coordinator ","type":"coordinator","software_build_id":"20240101"}""");

        var coordinator = device.Should().BeOfType<DiscoveredCoordinatorDevice>().Subject;
        coordinator.SourceId.Should().Be("0x00");
        coordinator.FriendlyName.Should().Be("Coordinator");
        coordinator.FirmwareVersion.Should().NotBeNull();
        coordinator.NetworkAddress.Should().BeNull();
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"type":"EndDevice"}""")]
    [InlineData("""{"ieee_address":" ","type":"EndDevice"}""")]
    public void An_entry_without_an_address_or_name_is_not_a_device(string entry)
    {
        Parse(entry).Should().BeNull();
    }

    [Fact]
    public void An_entry_without_an_ieee_address_is_identified_by_its_friendly_name()
    {
        var device = Parse("""{"friendly_name":"lamp","type":"EndDevice"}""")!;

        device.SourceId.Should().Be("lamp");
        device.SourceTopic.Should().Be("lamp");
    }

    [Fact]
    public void Allowed_values_come_from_the_values_array_with_blank_entries_dropped()
    {
        var device = ParseExposes("""{"type":"enum","property":"mystery","access":1,"values":["a",1," ",true]}""");

        var unmapped = device.UnmappedProperties.Should().ContainSingle().Subject;
        unmapped.AllowedValues.Should().Equal("a", "1", "True");
    }

    [Fact]
    public void Allowed_values_of_a_binary_come_from_its_on_off_and_toggle_values()
    {
        var device = ParseExposes("""{"type":"binary","property":"flag","access":1,"value_on":"Y","value_off":"N","value_toggle":"T"}""");

        device.UnmappedProperties.Should().ContainSingle().Which.AllowedValues.Should().Equal("Y", "N", "T");
    }

    [Fact]
    public void An_expose_without_values_has_no_allowed_values_and_a_label_built_from_its_property()
    {
        var device = ParseExposes("""{"type":"text","property":"my_prop-name x","access":1}""");

        var unmapped = device.UnmappedProperties.Should().ContainSingle().Subject;
        unmapped.AllowedValues.Should().BeNull();
        unmapped.DisplayName.Should().Be("My Prop Name X");
    }
}
