using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Zigbee2Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class VacuumTests
{
    private static readonly Guid DeviceId = Guid.Parse("33333333-3333-3333-3333-333333333333");


    [Fact]
    public void ClassifyAndMap_StateExposeWithVacuumActivity_YieldsDiscoveredVacuumDevice()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "enum", Name = "state", Property = "state", Access = 7,
                    Values = new List<string> { "cleaning", "docked", "returning", "idle", "paused", "error" } },
            new() { Type = "numeric", Name = "battery", Property = "battery", Access = 1, Min = 0, Max = 100 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xvacuum01", "robovac", "zigbee2mqtt/robovac", exposes);

        discovered.Should().BeOfType<DiscoveredVacuumDevice>(
            "a state expose whose Values are vacuum lifecycle tokens classifies as a Vacuum, not a Switch");
    }

    [Fact]
    public void ClassifyAndMap_VacuumWithBatteryAndFanSpeed_IsNotSensor()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "enum", Name = "state", Property = "state", Access = 7,
                    Values = new List<string> { "cleaning", "docked" } },
            new() { Type = "numeric", Name = "battery", Property = "battery", Access = 1, Min = 0, Max = 100 },
            new() { Type = "enum", Name = "fan_speed", Property = "fan_speed", Access = 7,
                    Values = new List<string> { "low", "medium", "high", "max" } },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xvacuum02", "robovac2", "zigbee2mqtt/robovac2", exposes);

        discovered.Should().BeOfType<DiscoveredVacuumDevice>(
            "a battery-and-fan_speed-bearing vacuum is a Vacuum, never a Sensor");
        var vacuum = (DiscoveredVacuumDevice)discovered;
        vacuum.FanSpeed.Should().NotBeNull("the fan_speed expose must populate the FanSpeed feature");
        vacuum.BatteryLevel.Should().NotBeNull("the battery expose must populate BatteryLevel");
        vacuum.Command.Should().NotBeNull("a controllable Command feature is synthesized for the verb set");
        vacuum.Command!.IsControllable.Should().BeTrue("the synthesized command feature is controllable");
    }

    [Fact]
    public void ClassifyAndMap_PlainOnOffState_IsSwitch_NotVacuum()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "state", Property = "state", Access = 7,
                    Values = new List<string> { "ON", "OFF" } },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xswitch01", "wall_switch", "zigbee2mqtt/wall_switch", exposes);

        discovered.Should().NotBeOfType<DiscoveredVacuumDevice>(
            "an ON/OFF state with no vacuum tokens is a switch, not a vacuum");
    }

    [Fact]
    public void ClassifyAndMap_PlainBatterySensor_IsSensor_NotVacuum()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "temperature", Property = "temperature", Access = 1 },
            new() { Type = "numeric", Name = "battery", Property = "battery", Access = 1, Min = 0, Max = 100 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xsensor01", "temp_sensor", "zigbee2mqtt/temp_sensor", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>(
            "a temperature+battery device with no vacuum state tokens is a Sensor, not a Vacuum");
    }


    [Theory]
    [InlineData("cleaning", "cleaning")]
    [InlineData("clean", "cleaning")]
    [InlineData("charging", "docked")]
    [InlineData("docked", "docked")]
    [InlineData("returning", "returning")]
    [InlineData("go_home", "returning")]
    [InlineData("error", "error")]
    public void Parse_Activity_MapsVendorTokenToCanonical(string wire, string canonical)
    {
        var discovered = VacuumWithActivity();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvacuum01", friendlyName: "robovac",
            rawPayload: $$"""{"state": "{{wire}}"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<VacuumDevice>("a vacuum payload maps to VacuumDevice");
        var vacuum = (VacuumDevice)result!;
        vacuum.Activity.Should().Be(canonical,
            $"the vendor '{wire}' token maps to canonical '{canonical}', never the vendor string");
    }

    [Fact]
    public void Parse_FanSpeed_OpenEnum_ReadVerbatim()
    {
        var discovered = VacuumWithFanSpeed();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvacuum02", friendlyName: "robovac2",
            rawPayload: """{"state": "cleaning", "fan_speed": "turbo"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<VacuumDevice>();
        var vacuum = (VacuumDevice)result!;
        vacuum.FanSpeed.Should().Be("turbo", "the OpenEnum fan-speed vendor string is read back verbatim");
    }

    [Fact]
    public void Parse_Command_IsAlwaysNull_OnReadPath()
    {
        var discovered = VacuumWithActivity();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvacuum01", friendlyName: "robovac",
            rawPayload: """{"state": "cleaning"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<VacuumDevice>();
        var vacuum = (VacuumDevice)result!;
        vacuum.Command.Should().BeNull("the command is write-only intent and is never present in reported state");
    }

    [Fact]
    public void Parse_Battery_CarriedThrough()
    {
        var discovered = VacuumWithBattery();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvacuum03", friendlyName: "robovac3",
            rawPayload: """{"state": "docked", "battery": 84}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<VacuumDevice>();
        var vacuum = (VacuumDevice)result!;
        vacuum.BatteryLevel.Should().Be(84, "the battery percentage is passed through unchanged");
    }


    [Theory]
    [InlineData(VacuumCommandTokens.Start, "start")]
    [InlineData(VacuumCommandTokens.Pause, "pause")]
    [InlineData(VacuumCommandTokens.Stop, "stop")]
    [InlineData(VacuumCommandTokens.ReturnToBase, "return_to_base")]
    [InlineData(VacuumCommandTokens.Locate, "locate")]
    public void Translate_Command_EmitsWireVerb_OnStateKey(string canonicalVerb, string wireVerb)
    {
        var discovered = SimpleVacuumDevice();
        var command = DeviceCommand.Single(DeviceType.Vacuum, DeviceCommandValue.Enum("vacuum.command", canonicalVerb));

        var wire = Zigbee2MqttCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("state", "the vacuum command is written to the device's `state` /set key");
        wire["state"].Should().Be(wireVerb, $"canonical '{canonicalVerb}' maps to the Z2M wire verb '{wireVerb}'");
    }

    [Fact]
    public void Translate_FanSpeed_OpenEnum_PassedThroughVerbatim()
    {
        var discovered = VacuumWithFanSpeedFeature();
        var command = DeviceCommand.Single(DeviceType.Vacuum, DeviceCommandValue.OpenEnum("vacuum.fanSpeed", "max"));

        var wire = Zigbee2MqttCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("fan_speed", "the fan-speed key must appear on the wire");
        wire["fan_speed"].Should().Be("max", "the OpenEnum fan-speed value is passed through verbatim");
    }

    [Fact]
    public void Translate_NoVacuumKey_RefusesTheCommand()
    {
        var discovered = SimpleVacuumDevice();
        var command = new DeviceCommand(DeviceType.Vacuum, Array.Empty<DeviceCommandValue>());

        var act = () => Zigbee2MqttCommandTranslator.Translate(command, discovered);

        act.Should().Throw<NotSupportedException>("a command with nothing to send must fail, not be recorded as sent");
    }


    private static DiscoveredVacuumDevice SimpleVacuumDevice() =>
        new(
            SourceId: "0xvacuum01",
            FriendlyName: "robovac",
            SourceTopic: "zigbee2mqtt/robovac",
            Command: new DiscoveredEnumFeature("state", "Command", IsControllable: true, VacuumCommandTokens.All));

    private static DiscoveredVacuumDevice VacuumWithActivity() =>
        new(
            SourceId: "0xvacuum01",
            FriendlyName: "robovac",
            SourceTopic: "zigbee2mqtt/robovac",
            Activity: new DiscoveredEnumFeature("state", "Activity", IsControllable: false, VacuumActivityTokens.All),
            Command: new DiscoveredEnumFeature("state", "Command", IsControllable: true, VacuumCommandTokens.All));

    private static DiscoveredVacuumDevice VacuumWithFanSpeed() =>
        new(
            SourceId: "0xvacuum02",
            FriendlyName: "robovac2",
            SourceTopic: "zigbee2mqtt/robovac2",
            Activity: new DiscoveredEnumFeature("state", "Activity", IsControllable: false, VacuumActivityTokens.All),
            FanSpeed: new DiscoveredEnumFeature("fan_speed", "Fan Speed", IsControllable: true,
                new[] { "low", "medium", "high", "turbo" }));

    private static DiscoveredVacuumDevice VacuumWithFanSpeedFeature() =>
        new(
            SourceId: "0xvacuum02",
            FriendlyName: "robovac2",
            SourceTopic: "zigbee2mqtt/robovac2",
            Command: new DiscoveredEnumFeature("state", "Command", IsControllable: true, VacuumCommandTokens.All),
            FanSpeed: new DiscoveredEnumFeature("fan_speed", "Fan Speed", IsControllable: true,
                new[] { "low", "medium", "high", "max" }));

    private static DiscoveredVacuumDevice VacuumWithBattery() =>
        new(
            SourceId: "0xvacuum03",
            FriendlyName: "robovac3",
            SourceTopic: "zigbee2mqtt/robovac3",
            Activity: new DiscoveredEnumFeature("state", "Activity", IsControllable: false, VacuumActivityTokens.All),
            BatteryLevel: new DiscoveredNumericFeature("battery", "Battery Level", IsControllable: false,
                MinValue: 0, MaxValue: 100, Step: 1));
}
