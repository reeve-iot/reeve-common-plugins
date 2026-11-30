using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Zigbee2Mqtt;
using Xunit;
using FlatExpose = Reeve.Plugins.Zigbee2Mqtt.Zigbee2MqttPlugin.FlatExpose;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class ClassifierCrossTypeTests
{
    private static TypedDiscoveredDevice Classify(params FlatExpose[] exposes) =>
        Zigbee2MqttPlugin.ClassifyAndMapDevice("0xnode01", "node", "zigbee2mqtt/node", [.. exposes]);

    private static FlatExpose Binary(string property, int access = 1) =>
        new FlatExpose { Type = "binary", Name = property, Property = property, Access = access, Values = ["ON", "OFF"] };

    [Fact]
    public void Vacuum_StateLifecycleEnum_RoutesVacuum()
    {
        var d = Classify(
            new FlatExpose { Type = "enum", Name = "state", Property = "state", Access = 7,
                    Values = ["cleaning", "docked", "returning", "paused"] },
            new FlatExpose { Type = "numeric", Name = "battery", Property = "battery", Access = 1, Min = 0, Max = 100 });

        d.Should().BeOfType<DiscoveredVacuumDevice>();
    }

    [Fact]
    public void WaterHeater_WritableTempPlusStatePlusMarker_RoutesWaterHeater()
    {
        var d = Classify(
            Binary("state", access: 7),
            new FlatExpose { Type = "numeric", Name = "temperature", Property = "temperature", Access = 7, Min = 30, Max = 80, Unit = "°C" },
            new FlatExpose { Type = "enum", Name = "operation_mode", Property = "operation_mode", Access = 7,
                    Values = ["off", "eco", "heat_pump"] });

        d.Should().BeOfType<DiscoveredWaterHeaterDevice>();
    }

    [Fact]
    public void MediaPlayer_MediaStateExpose_RoutesMediaPlayer()
    {
        var d = Classify(
            new FlatExpose { Type = "enum", Name = "media_state", Property = "media_state", Access = 1,
                    Values = ["playing", "paused", "idle"] },
            new FlatExpose { Type = "numeric", Name = "volume", Property = "volume", Access = 7, Min = 0, Max = 100 });

        d.Should().BeOfType<DiscoveredMediaPlayerDevice>();
    }

    [Fact]
    public void GasDetector_GasBoolean_RoutesGasDetector()
    {
        var d = Classify(Binary("gas"));

        d.Should().BeOfType<DiscoveredGasDetectorDevice>();
    }

    [Fact]
    public void AlarmControlPanel_ArmModeExpose_RoutesAlarmControlPanel()
    {
        var d = Classify(
            new FlatExpose { Type = "enum", Name = "arm_mode", Property = "arm_mode", Access = 7,
                    Values = ["disarm", "arm_all_zones", "arm_day_zones"] });

        d.Should().BeOfType<DiscoveredAlarmControlPanelDevice>();
    }

    [Fact]
    public void GasDetector_DoesNotSwallow_SmokeCoDetector()
    {
        var d = Classify(Binary("smoke"), Binary("gas"));

        d.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>(
            "smoke/CO is classified before gas; a combined alarm is a SmokeCoDetector, not a GasDetector");
    }

    [Fact]
    public void Vacuum_DoesNotSwallow_Valve()
    {
        var d = Classify(
            new FlatExpose { Type = "enum", Name = "state", Property = "state", Access = 7, Values = ["OPEN", "CLOSE"] });

        d.Should().BeOfType<DiscoveredValveDevice>(
            "OPEN/CLOSE state values are a valve, not vacuum lifecycle tokens");
    }

    [Fact]
    public void WaterHeater_DoesNotSwallow_Humidifier()
    {
        var d = Classify(
            Binary("state", access: 7),
            new FlatExpose { Type = "numeric", Name = "humidity", Property = "humidity", Access = 7, Min = 30, Max = 80 });

        d.Should().BeOfType<DiscoveredHumidifierDevice>(
            "a writable humidity setpoint (no temperature setpoint) is a Humidifier, not a WaterHeater");
    }

    [Fact]
    public void AlarmControlPanel_DoesNotSwallow_SceneController()
    {
        var d = Classify(
            new FlatExpose { Type = "enum", Name = "action", Property = "action", Access = 1,
                    Values = ["single", "double", "hold"] });

        d.Should().BeOfType<DiscoveredSceneControllerDevice>(
            "an action-only remote is a SceneController, not an AlarmControlPanel (no arm_mode)");
    }

    [Fact]
    public void Thermostat_StillClimate_NotWaterHeater()
    {
        var d = Classify(
            new FlatExpose { Type = "numeric", Name = "local_temperature", Property = "local_temperature", Access = 1, Min = 5, Max = 35 },
            new FlatExpose { Type = "numeric", Name = "occupied_heating_setpoint", Property = "occupied_heating_setpoint", Access = 7, Min = 5, Max = 35 },
            Binary("state", access: 7));

        d.Should().BeOfType<DiscoveredClimateDevice>(
            "local_temperature + heating setpoint is a thermostat (Climate), never a WaterHeater");
    }

    [Fact]
    public void TemperatureHumiditySensor_StillSensor()
    {
        var d = Classify(
            new FlatExpose { Type = "numeric", Name = "temperature", Property = "temperature", Access = 1, Min = -20, Max = 60 },
            new FlatExpose { Type = "numeric", Name = "humidity", Property = "humidity", Access = 1, Min = 0, Max = 100 });

        d.Should().BeOfType<DiscoveredSensorDevice>(
            "a read-only temperature+humidity sensor stays a Sensor (setpoints are not writable)");
    }

    [Fact]
    public void SmokeCoDetector_StillSmokeCo_NotGasDetector()
    {
        var d = Classify(Binary("smoke"), Binary("battery_low"));

        d.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>();
    }

    [Fact]
    public void PlainSwitch_StillSwitch()
    {
        var d = Classify(Binary("state", access: 7));

        d.Should().BeOfType<DiscoveredSwitchDevice>(
            "a plain on/off switch is unaffected by the other classifier arms");
    }

    [Fact]
    public void SceneController_StillSceneController()
    {
        var d = Classify(
            new FlatExpose { Type = "enum", Name = "action", Property = "action", Access = 1, Values = ["on", "off", "brightness_up"] });

        d.Should().BeOfType<DiscoveredSceneControllerDevice>();
    }
}
