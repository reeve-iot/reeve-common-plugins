using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Zigbee2Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class WaterHeaterTests
{
    private static readonly Guid DeviceId = Guid.Parse("33333333-3333-3333-3333-333333333333");


    [Fact]
    public void ClassifyAndMap_WritableTemperatureSetpointPlusStateAndAwayMode_YieldsWaterHeater()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "state", Property = "state", Access = 7,
                    Values = new List<string> { "ON", "OFF" } },
            new() { Type = "numeric", Name = "temperature", Property = "temperature", Access = 7, Min = 30, Max = 80, Unit = "°C" },
            new() { Type = "binary", Name = "away_mode", Property = "away_mode", Access = 7,
                    Values = new List<string> { "ON", "OFF" } },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xwh01", "boiler", "zigbee2mqtt/boiler", exposes);

        discovered.Should().BeOfType<DiscoveredWaterHeaterDevice>(
            "a writable temperature setpoint + state + away_mode is a water heater, not a switch/sensor");
    }

    [Fact]
    public void ClassifyAndMap_WritableTemperaturePlusOperationMode_YieldsWaterHeater_WithMode()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "state", Property = "state", Access = 7,
                    Values = new List<string> { "ON", "OFF" } },
            new() { Type = "numeric", Name = "temperature", Property = "temperature", Access = 7, Min = 30, Max = 80 },
            new() { Type = "enum", Name = "operation_mode", Property = "operation_mode", Access = 7,
                    Values = new List<string> { "eco", "electric", "high_demand" } },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xwh02", "heat_pump_boiler", "zigbee2mqtt/heat_pump_boiler", exposes);

        discovered.Should().BeOfType<DiscoveredWaterHeaterDevice>();
        var wh = (DiscoveredWaterHeaterDevice)discovered;
        wh.Mode.Should().NotBeNull("operation_mode is the water-heater mode marker");
        wh.Mode!.AllowedValues.Should().Contain(new[] { "eco", "electric", "high_demand" },
            "OpenEnum modes are carried verbatim (no canonical mapping)");
        wh.TargetTemperature.Should().NotBeNull("the writable `temperature` expose is the target setpoint");
    }

    [Fact]
    public void ClassifyAndMap_Thermostat_StaysClimate_NotWaterHeater()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "local_temperature", Property = "local_temperature", Access = 5, Unit = "°C" },
            new() { Type = "numeric", Name = "occupied_heating_setpoint", Property = "occupied_heating_setpoint", Access = 7, Min = 5, Max = 35, Unit = "°C" },
            new() { Type = "enum", Name = "system_mode", Property = "system_mode", Access = 7,
                    Values = new List<string> { "off", "heat", "auto" } },
            new() { Type = "binary", Name = "away_mode", Property = "away_mode", Access = 7,
                    Values = new List<string> { "ON", "OFF" } },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xtrv01", "living_room_trv", "zigbee2mqtt/living_room_trv", exposes);

        discovered.Should().BeOfType<DiscoveredClimateDevice>(
            "a device with local_temperature + a heating setpoint is a thermostat (Climate), not a water heater");
        discovered.Should().NotBeOfType<DiscoveredWaterHeaterDevice>();
    }

    [Fact]
    public void ClassifyAndMap_TemperatureHumiditySensor_StaysSensor_NotWaterHeater()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "temperature", Property = "temperature", Access = 5, Unit = "°C" },
            new() { Type = "numeric", Name = "humidity", Property = "humidity", Access = 5, Unit = "%" },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xsensor01", "th_sensor", "zigbee2mqtt/th_sensor", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>(
            "a read-only temperature/humidity device is a Sensor, not a water heater");
        discovered.Should().NotBeOfType<DiscoveredWaterHeaterDevice>();
    }

    [Fact]
    public void ClassifyAndMap_ReadOnlyTemperatureWithState_DoesNotMatchWaterHeater()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "state", Property = "state", Access = 7,
                    Values = new List<string> { "ON", "OFF" } },
            new() { Type = "numeric", Name = "temperature", Property = "temperature", Access = 5, Unit = "°C" },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xplug01", "smart_plug_with_temp", "zigbee2mqtt/smart_plug_with_temp", exposes);

        discovered.Should().NotBeOfType<DiscoveredWaterHeaterDevice>(
            "a read-only temperature + state with no water-heater marker is not a water heater");
    }


    [Fact]
    public void Parse_StateOn_YieldsIsOnTrue()
    {
        var discovered = FullWaterHeater();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId, "0xwh01", "boiler",
            rawPayload: """{"state": "ON"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<WaterHeaterDevice>("a water-heater payload maps to WaterHeaterDevice");
        ((WaterHeaterDevice)result!).IsOn.Should().BeTrue("state:ON → IsOn = true");
    }

    [Fact]
    public void Parse_StateAbsent_YieldsIsOnFalse()
    {
        var discovered = FullWaterHeater();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId, "0xwh01", "boiler",
            rawPayload: """{}""",
            online: true, lastUpdateUtc: null);

        ((WaterHeaterDevice)result!).IsOn.Should().BeFalse("an absent state key defaults to false");
    }

    [Fact]
    public void Parse_Temperatures_CarriedThrough_As_Celsius()
    {
        var discovered = FullWaterHeater();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId, "0xwh01", "boiler",
            rawPayload: """{"state": "ON", "current_temperature": 48.5, "temperature": 60}""",
            online: true, lastUpdateUtc: null);

        var wh = (WaterHeaterDevice)result!;
        wh.CurrentTemperature.Should().Be(48.5, "the current temperature is surfaced as-is (°C)");
        wh.TargetTemperature.Should().Be(60, "the target setpoint is surfaced as-is (°C)");
    }

    [Fact]
    public void Parse_Mode_OpenEnum_SurfacedVerbatim()
    {
        var discovered = FullWaterHeater();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId, "0xwh01", "boiler",
            rawPayload: """{"state": "ON", "operation_mode": "heat_pump"}""",
            online: true, lastUpdateUtc: null);

        ((WaterHeaterDevice)result!).Mode.Should().Be("heat_pump",
            "the vendor mode string is surfaced as-is (OpenEnum), never mapped/dropped");
    }

    [Fact]
    public void Parse_AwayMode_On_YieldsAwayModeTrue()
    {
        var discovered = FullWaterHeater();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId, "0xwh01", "boiler",
            rawPayload: """{"state": "ON", "away_mode": "ON"}""",
            online: true, lastUpdateUtc: null);

        ((WaterHeaterDevice)result!).AwayMode.Should().BeTrue("away_mode:ON → AwayMode = true");
    }

    [Fact]
    public void Parse_OptionalKeysAbsent_YieldNull()
    {
        var discovered = FullWaterHeater();
        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId, "0xwh01", "boiler",
            rawPayload: """{"state": "OFF"}""",
            online: true, lastUpdateUtc: null);

        var wh = (WaterHeaterDevice)result!;
        wh.CurrentTemperature.Should().BeNull("absent current_temperature → null");
        wh.TargetTemperature.Should().BeNull("absent temperature → null");
        wh.Mode.Should().BeNull("absent operation_mode → null");
        wh.AwayMode.Should().BeNull("absent away_mode → null");
    }


    [Fact]
    public void Translate_IsOn_True_Emits_ON_On_StateKey()
    {
        var discovered = FullWaterHeater();
        var command = DeviceCommand.Single(DeviceType.WaterHeater, DeviceCommandValue.Toggle("waterheater.isOn", true));

        var wire = Zigbee2MqttCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("state", "the on/off key on the device is 'state'");
        wire["state"].Should().Be("ON", "IsOn=true → wire 'ON'");
    }

    [Fact]
    public void Translate_TargetTemperature_Emits_Identity_Celsius()
    {
        var discovered = FullWaterHeater();
        var command = DeviceCommand.Single(DeviceType.WaterHeater, DeviceCommandValue.Number("waterheater.targetTemperature", 62));

        var wire = Zigbee2MqttCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("temperature", "the target setpoint key is 'temperature'");
        wire["temperature"].Should().Be(62d, "°C is identity on both sides — no scale change");
    }

    [Fact]
    public void Translate_Mode_OpenEnum_Emits_Verbatim()
    {
        var discovered = FullWaterHeater();
        var command = DeviceCommand.Single(DeviceType.WaterHeater, DeviceCommandValue.OpenEnum("waterheater.mode", "performance"));

        var wire = Zigbee2MqttCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("operation_mode", "the discovered mode key is 'operation_mode'");
        wire["operation_mode"].Should().Be("performance", "OpenEnum mode is passed through verbatim");
    }

    [Fact]
    public void Translate_AwayMode_True_Emits_ON_On_AwayModeKey()
    {
        var discovered = FullWaterHeater();
        var command = DeviceCommand.Single(DeviceType.WaterHeater, DeviceCommandValue.Toggle("waterheater.awayMode", true));

        var wire = Zigbee2MqttCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("away_mode");
        wire["away_mode"].Should().Be("ON", "AwayMode=true → wire 'ON'");
    }

    [Fact]
    public void Translate_NoKey_RefusesTheCommand()
    {
        var discovered = FullWaterHeater();
        var command = new DeviceCommand(DeviceType.WaterHeater, Array.Empty<DeviceCommandValue>());

        var act = () => Zigbee2MqttCommandTranslator.Translate(command, discovered);

        act.Should().Throw<NotSupportedException>("a command with nothing to send must fail, not be recorded as sent");
    }

    [Fact]
    public void Translate_TargetTemperature_Refused_WhenDeviceLacksSetpoint()
    {
        var discovered = MinimalWaterHeater();
        var command = DeviceCommand.Single(DeviceType.WaterHeater, DeviceCommandValue.Number("waterheater.targetTemperature", 62));

        var act = () => Zigbee2MqttCommandTranslator.Translate(command, discovered);

        act.Should().Throw<NotSupportedException>("the device did not discover a target-temperature key, so nothing can be sent");
    }


    private static DiscoveredWaterHeaterDevice FullWaterHeater() =>
        new(
            SourceId: "0xwh01",
            FriendlyName: "boiler",
            SourceTopic: "zigbee2mqtt/boiler",
            IsOn: new DiscoveredToggleFeature("state", "State", IsControllable: true),
            CurrentTemperature: new DiscoveredNumericFeature("current_temperature", "Current Temperature", IsControllable: false, MinValue: 0, MaxValue: 100, Step: 0.5),
            TargetTemperature: new DiscoveredNumericFeature("temperature", "Target Temperature", IsControllable: true, MinValue: 30, MaxValue: 80, Step: 0.5),
            Mode: new DiscoveredEnumFeature("operation_mode", "Mode", IsControllable: true,
                AllowedValues: new[] { "off", "eco", "electric", "gas", "heat_pump", "high_demand", "performance" }),
            AwayMode: new DiscoveredToggleFeature("away_mode", "Away Mode", IsControllable: true));

    private static DiscoveredWaterHeaterDevice MinimalWaterHeater() =>
        new(
            SourceId: "0xwh02",
            FriendlyName: "simple_boiler",
            SourceTopic: "zigbee2mqtt/simple_boiler",
            IsOn: new DiscoveredToggleFeature("state", "State", IsControllable: true));
}
