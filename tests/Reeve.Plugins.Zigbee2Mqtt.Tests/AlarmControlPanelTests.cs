using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Zigbee2Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class AlarmControlPanelTests
{
    private static readonly Guid DeviceId = Guid.Parse("33333333-3333-3333-3333-333333333333");


    [Fact]
    public void ClassifyAndMap_ArmModeExpose_YieldsAlarmControlPanel()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "enum", Name = "arm_mode", Property = "arm_mode", Access = 7,
                    Values = new List<string> { "disarm", "arm_all_zones", "arm_day_zones", "arm_night_zones" } },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xkeypad01", "front_keypad", "zigbee2mqtt/front_keypad", exposes);

        discovered.Should().BeOfType<DiscoveredAlarmControlPanelDevice>(
            "a device with a writable arm_mode is an alarm control panel");
    }

    [Fact]
    public void ClassifyAndMap_ArmModeWithAction_PrefersAlarmPanel_OverSceneController()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "enum", Name = "action", Property = "action", Access = 1,
                    Values = new List<string> { "arm_all_zones", "disarm", "emergency" } },
            new() { Type = "enum", Name = "arm_mode", Property = "arm_mode", Access = 7,
                    Values = new List<string> { "disarm", "arm_all_zones" } },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xkeypad02", "keypad_with_action", "zigbee2mqtt/keypad_with_action", exposes);

        discovered.Should().BeOfType<DiscoveredAlarmControlPanelDevice>(
            "arm_mode must take precedence over the action-only SceneController path");
    }

    [Fact]
    public void ClassifyAndMap_ArmMode_NarrowsAdvertisedValuesToCanonicalTokens()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "enum", Name = "arm_mode", Property = "arm_mode", Access = 7,
                    Values = new List<string> { "disarm", "arm_all_zones", "arm_day_zones", "arm_night_zones" } },
        };

        var discovered = (DiscoveredAlarmControlPanelDevice)Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xkeypad03", "kp3", "zigbee2mqtt/kp3", exposes);

        discovered.State.AllowedValues.Should().BeEquivalentTo(new[]
        {
            AlarmControlPanelStateTokens.Disarmed,
            AlarmControlPanelStateTokens.ArmedAway,
            AlarmControlPanelStateTokens.ArmedHome,
            AlarmControlPanelStateTokens.ArmedNight,
        }, "advertised vendor arm strings narrow to their canonical tokens, never the raw vendor string");
        discovered.State.IsControllable.Should().BeTrue("access:7 → arm_mode is writable");
    }


    [Theory]
    [InlineData("disarm", "disarmed")]
    [InlineData("disarmed", "disarmed")]
    [InlineData("arm_all_zones", "armed_away")]
    [InlineData("arm_away", "armed_away")]
    [InlineData("arm_day_zones", "armed_home")]
    [InlineData("arm_home", "armed_home")]
    [InlineData("arm_night_zones", "armed_night")]
    [InlineData("arm_night", "armed_night")]
    [InlineData("armed_vacation", "armed_vacation")]
    [InlineData("armed_custom_bypass", "armed_custom_bypass")]
    [InlineData("pending", "pending")]
    [InlineData("arming", "arming")]
    [InlineData("disarming", "disarming")]
    [InlineData("triggered", "triggered")]
    public void Parse_ArmMode_MapsToCanonicalStateToken(string wire, string expectedCanonical)
    {
        var discovered = SimplePanel();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xkeypad01", friendlyName: "front_keypad",
            rawPayload: $$"""{"arm_mode": "{{wire}}"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<AlarmControlPanelDevice>();
        var panel = (AlarmControlPanelDevice)result!;
        panel.State.Should().Be(expectedCanonical,
            $"the Z2M arm_mode '{wire}' maps to the canonical token '{expectedCanonical}', never the vendor string");
    }

    [Fact]
    public void Parse_AbsentState_DefaultsToDisarmed()
    {
        var discovered = SimplePanel();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xkeypad01", friendlyName: "front_keypad",
            rawPayload: """{}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<AlarmControlPanelDevice>();
        var panel = (AlarmControlPanelDevice)result!;
        panel.State.Should().Be(AlarmControlPanelStateTokens.Disarmed,
            "an absent / unrecognised arm_mode read defaults to disarmed (never an armed state)");
    }

    [Fact]
    public void Parse_BatteryLow_ReadWhenDiscovered()
    {
        var discovered = PanelWithBattery();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xkeypad04", friendlyName: "kp4",
            rawPayload: """{"arm_mode": "arm_all_zones", "battery_low": true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<AlarmControlPanelDevice>();
        var panel = (AlarmControlPanelDevice)result!;
        panel.State.Should().Be(AlarmControlPanelStateTokens.ArmedAway);
        panel.BatteryLow.Should().BeTrue("the battery_low flag is read when the device discovered it");
    }


    [Theory]
    [InlineData("disarmed", "disarm")]
    [InlineData("armed_away", "arm_all_zones")]
    [InlineData("armed_home", "arm_day_zones")]
    [InlineData("armed_night", "arm_night_zones")]
    public void Translate_TargetToken_EmitsArmModeWireCommand(string canonicalTarget, string expectedWire)
    {
        var discovered = SimplePanel();
        var command = DeviceCommand.Single(
            DeviceType.AlarmControlPanel, DeviceCommandValue.Enum("alarmcontrolpanel.state", canonicalTarget));

        var wire = Zigbee2MqttCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("arm_mode", "the arm/disarm command is written to the device's arm_mode key");
        wire["arm_mode"].Should().Be(expectedWire,
            $"the canonical target '{canonicalTarget}' maps to the Z2M wire command '{expectedWire}'");
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("arming")]
    [InlineData("disarming")]
    [InlineData("triggered")]
    public void Translate_TransitionalToken_Throws_NeverFabricatesWire(string transitional)
    {
        var discovered = SimplePanel();
        var command = DeviceCommand.Single(
            DeviceType.AlarmControlPanel, DeviceCommandValue.Enum("alarmcontrolpanel.state", transitional));

        var act = () => Zigbee2MqttCommandTranslator.Translate(command, discovered);

        act.Should().Throw<FormatException>(
            $"'{transitional}' is a transitional/read-back token with no arm-mode wire form");
    }

    [Fact]
    public void Translate_NoStateKey_RefusesTheCommand()
    {
        var discovered = SimplePanel();
        var command = new DeviceCommand(DeviceType.AlarmControlPanel, Array.Empty<DeviceCommandValue>());

        var act = () => Zigbee2MqttCommandTranslator.Translate(command, discovered);

        act.Should().Throw<NotSupportedException>("a command with nothing to send must fail, not be recorded as sent");
    }


    private static DiscoveredAlarmControlPanelDevice SimplePanel() =>
        new(
            SourceId: "0xkeypad01",
            FriendlyName: "front_keypad",
            SourceTopic: "zigbee2mqtt/front_keypad",
            State: new DiscoveredEnumFeature("arm_mode", "Arm Mode", IsControllable: true,
                AllowedValues: AlarmControlPanelStateTokens.Targets));

    private static DiscoveredAlarmControlPanelDevice PanelWithBattery() =>
        new(
            SourceId: "0xkeypad04",
            FriendlyName: "kp4",
            SourceTopic: "zigbee2mqtt/kp4",
            State: new DiscoveredEnumFeature("arm_mode", "Arm Mode", IsControllable: true,
                AllowedValues: AlarmControlPanelStateTokens.Targets),
            BatteryLow: new DiscoveredToggleFeature("battery_low", "Battery Low", IsControllable: false));
}
