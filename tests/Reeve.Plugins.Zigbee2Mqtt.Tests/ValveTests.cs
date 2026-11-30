using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Zigbee2Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class ValveTests
{
    private static readonly Guid DeviceId = Guid.Parse("22222222-2222-2222-2222-222222222222");


    [Fact]
    public void ClassifyAndMap_StateExposeWithOpenClose_YieldsDiscoveredValveDevice()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "enum", Name = "state", Property = "state", Access = 7,
                    Values = new List<string> { "OPEN", "CLOSE" } },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xvalve01", "garden_tap", "zigbee2mqtt/garden_tap", exposes);

        discovered.Should().BeOfType<DiscoveredValveDevice>(
            "a state expose with OPEN/CLOSE values must be classified as a Valve, not a Switch");
    }

    [Fact]
    public void ClassifyAndMap_StateExposeOnOff_YieldsSwitch_NotValve()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "state", Property = "state", Access = 7,
                    Values = new List<string> { "ON", "OFF" } },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xswitch01", "light_switch", "zigbee2mqtt/light_switch", exposes);

        discovered.Should().NotBeOfType<DiscoveredValveDevice>(
            "a state expose with ON/OFF is a switch/light, not a valve");
    }

    [Fact]
    public void ClassifyAndMap_ValveWithPosition_YieldsPositionFeature()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "enum", Name = "state", Property = "state", Access = 7,
                    Values = new List<string> { "OPEN", "CLOSE" } },
            new() { Type = "numeric", Name = "position", Property = "position", Access = 7, Min = 0, Max = 100 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xvalve02", "pool_valve", "zigbee2mqtt/pool_valve", exposes);

        discovered.Should().BeOfType<DiscoveredValveDevice>("a position-capable device is still a valve");
        var valve = (DiscoveredValveDevice)discovered;
        valve.Position.Should().NotBeNull("the position expose must populate the Position discovery feature");
        valve.Position!.IsControllable.Should().BeTrue("access:7 → position is settable");
    }


    [Fact]
    public void Parse_StateOpen_YieldsIsOpenTrue()
    {
        var discovered = SimpleValveDevice();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvalve01", friendlyName: "garden_tap",
            rawPayload: """{"state": "OPEN"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<ValveDevice>("a valve payload maps to ValveDevice");
        var valve = (ValveDevice)result!;
        valve.IsOpen.Should().BeTrue("state:OPEN → IsOpen = true");
    }

    [Fact]
    public void Parse_StateClose_YieldsIsOpenFalse()
    {
        var discovered = SimpleValveDevice();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvalve01", friendlyName: "garden_tap",
            rawPayload: """{"state": "CLOSE"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<ValveDevice>();
        var valve = (ValveDevice)result!;
        valve.IsOpen.Should().BeFalse("state:CLOSE → IsOpen = false");
    }

    [Fact]
    public void Parse_StateAbsent_YieldsIsOpenFalse()
    {
        var discovered = SimpleValveDevice();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvalve01", friendlyName: "garden_tap",
            rawPayload: """{}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<ValveDevice>();
        var valve = (ValveDevice)result!;
        valve.IsOpen.Should().BeFalse("an absent state key defaults to false");
    }

    [Fact]
    public void Parse_ValveState_Opening_Maps_To_Canonical_Token()
    {
        var discovered = ValveDeviceWithStateEnum();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvalve03", friendlyName: "pool_valve",
            rawPayload: """{"state": "OPEN", "valve_state": "OPENING"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<ValveDevice>();
        var valve = (ValveDevice)result!;
        valve.State.Should().Be(ValveStateTokens.Opening,
            "the vendor OPENING token maps to the canonical 'opening' token; never the vendor string");
    }

    [Fact]
    public void Parse_ValveState_Closing_Maps_To_Canonical_Token()
    {
        var discovered = ValveDeviceWithStateEnum();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvalve03", friendlyName: "pool_valve",
            rawPayload: """{"state": "CLOSE", "valve_state": "CLOSING"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<ValveDevice>();
        var valve = (ValveDevice)result!;
        valve.State.Should().Be(ValveStateTokens.Closing, "CLOSING → canonical 'closing'");
    }

    [Fact]
    public void Parse_Position_CarriedThrough_As_Integer()
    {
        var discovered = ValveDeviceWithPosition();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvalve04", friendlyName: "position_valve",
            rawPayload: """{"state": "OPEN", "position": 65}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<ValveDevice>();
        var valve = (ValveDevice)result!;
        valve.Position.Should().Be(65, "the position integer is passed through unchanged");
    }

    [Fact]
    public void Parse_Position_Absent_YieldsNull()
    {
        var discovered = ValveDeviceWithPosition();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvalve04", friendlyName: "position_valve",
            rawPayload: """{"state": "OPEN"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<ValveDevice>();
        var valve = (ValveDevice)result!;
        valve.Position.Should().BeNull("an absent position key in the payload → null");
    }


    [Fact]
    public void Translate_IsOpen_True_Emits_OPEN_On_Wire()
    {
        var discovered = SimpleValveDevice();
        var command = DeviceCommand.Single(DeviceType.Valve, DeviceCommandValue.Toggle("valve.isOpen", true));

        var wire = Zigbee2MqttCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("state", "the open/close state key on the Z2M device is 'state'");
        wire["state"].Should().Be("OPEN", "IsOpen=true maps to the Z2M wire value OPEN");
    }

    [Fact]
    public void Translate_IsOpen_False_Emits_CLOSE_On_Wire()
    {
        var discovered = SimpleValveDevice();
        var command = DeviceCommand.Single(DeviceType.Valve, DeviceCommandValue.Toggle("valve.isOpen", false));

        var wire = Zigbee2MqttCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("state");
        wire["state"].Should().Be("CLOSE", "IsOpen=false maps to the Z2M wire value CLOSE");
    }

    [Fact]
    public void Translate_Position_Emits_Clamped_Integer_On_Wire()
    {
        var discovered = ValveDeviceWithPosition();
        var command = DeviceCommand.Single(DeviceType.Valve, DeviceCommandValue.Number("valve.position", 72));

        var wire = Zigbee2MqttCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("position", "position key must appear on the wire");
        wire["position"].Should().Be(72, "position 72 → wire integer 72 (within 0–100)");
    }

    [Fact]
    public void Translate_NoValveKey_RefusesTheCommand()
    {
        var discovered = SimpleValveDevice();
        var command = new DeviceCommand(DeviceType.Valve, Array.Empty<DeviceCommandValue>());

        var act = () => Zigbee2MqttCommandTranslator.Translate(command, discovered);

        act.Should().Throw<NotSupportedException>("a command with nothing to send must fail, not be recorded as sent");
    }


    private static DiscoveredValveDevice SimpleValveDevice() =>
        new(
            SourceId: "0xvalve01",
            FriendlyName: "garden_tap",
            SourceTopic: "zigbee2mqtt/garden_tap",
            IsOpen: new DiscoveredToggleFeature("state", "State", IsControllable: true));

    private static DiscoveredValveDevice ValveDeviceWithStateEnum() =>
        new(
            SourceId: "0xvalve03",
            FriendlyName: "pool_valve",
            SourceTopic: "zigbee2mqtt/pool_valve",
            IsOpen: new DiscoveredToggleFeature("state", "State", IsControllable: true),
            State: new DiscoveredEnumFeature("valve_state", "Valve State", IsControllable: false,
                AllowedValues: new[] { "OPENING", "CLOSING", "STOPPED" }));

    private static DiscoveredValveDevice ValveDeviceWithPosition() =>
        new(
            SourceId: "0xvalve04",
            FriendlyName: "position_valve",
            SourceTopic: "zigbee2mqtt/position_valve",
            IsOpen: new DiscoveredToggleFeature("state", "State", IsControllable: true),
            Position: new DiscoveredNumericFeature("position", "Position", IsControllable: true,
                MinValue: 0, MaxValue: 100, Step: 1));
}
