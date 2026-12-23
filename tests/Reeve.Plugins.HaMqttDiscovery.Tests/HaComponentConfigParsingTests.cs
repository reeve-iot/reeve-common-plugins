using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public class HaComponentConfigParsingTests
{
    [Fact]
    public void Parse_WithLightComponent_ParsesSuccessfully()
    {
        var json = @"{
            ""unique_id"": ""light_kitchen"",
            ""name"": ""Kitchen Light"",
            ""state_topic"": ""zigbee2mqtt/kitchen_light/state"",
            ""command_topic"": ""zigbee2mqtt/kitchen_light/set"",
            ""brightness_state_topic"": ""zigbee2mqtt/kitchen_light/brightness"",
            ""brightness_command_topic"": ""zigbee2mqtt/kitchen_light/set/brightness"",
            ""color_temp_state_topic"": ""zigbee2mqtt/kitchen_light/color_temp"",
            ""color_temp_command_topic"": ""zigbee2mqtt/kitchen_light/set/color_temp"",
            ""availability_topic"": ""zigbee2mqtt/bridge/state"",
            ""device"": {
                ""identifiers"": [[""zigbee2mqtt"", ""0x123456""]],
                ""name"": ""Kitchen Light Device"",
                ""model"": ""IKEA Tradfri E27"",
                ""manufacturer"": ""IKEA""
            }
        }";

        var config = HaComponentConfig.Parse("light", "", "kitchen_light", json);

        config.Should().NotBeNull();
        config!.ComponentType.Should().Be("light");
        config.Name.Should().Be("Kitchen Light");
        config.StateTopic.Should().Be("zigbee2mqtt/kitchen_light/state");
        config.CommandTopic.Should().Be("zigbee2mqtt/kitchen_light/set");
        config.BrightnessStateTopic.Should().Be("zigbee2mqtt/kitchen_light/brightness");
        config.BrightnessCommandTopic.Should().Be("zigbee2mqtt/kitchen_light/set/brightness");
        config.Availability[0].Topic.Should().Be("zigbee2mqtt/bridge/state");
        config.DeviceSourceId.Should().Be("zigbee2mqtt_0x123456");
        config.DeviceName.Should().Be("Kitchen Light Device");
        config.DeviceModel.Should().Be("IKEA Tradfri E27");
        config.DeviceManufacturer.Should().Be("IKEA");
    }

    [Fact]
    public void Parse_WithClimateComponent_ParsesSuccessfully()
    {
        var json = @"{
            ""unique_id"": ""climate_bedroom"",
            ""name"": ""Bedroom Thermostat"",
            ""current_temperature_topic"": ""zigbee2mqtt/thermostat/current_temp"",
            ""temperature_state_topic"": ""zigbee2mqtt/thermostat/target_temp"",
            ""temperature_command_topic"": ""zigbee2mqtt/thermostat/set/temp"",
            ""mode_state_topic"": ""zigbee2mqtt/thermostat/mode"",
            ""mode_command_topic"": ""zigbee2mqtt/thermostat/set/mode"",
            ""modes"": [""heat"", ""cool"", ""auto"", ""off""],
            ""min_temp"": 5,
            ""max_temp"": 35,
            ""temp_step"": 0.5,
            ""availability_topic"": ""zigbee2mqtt/bridge/state"",
            ""device"": {
                ""identifiers"": [[""zigbee2mqtt"", ""0x789abc""]],
                ""name"": ""Bedroom Thermostat"",
                ""manufacturer"": ""Zigbee Device""
            }
        }";

        var config = HaComponentConfig.Parse("climate", "", "bedroom_thermostat", json);

        config.Should().NotBeNull();
        config!.ComponentType.Should().Be("climate");
        config.Name.Should().Be("Bedroom Thermostat");
        config.CurrentTemperatureTopic.Should().Be("zigbee2mqtt/thermostat/current_temp");
        config.TemperatureStateTopic.Should().Be("zigbee2mqtt/thermostat/target_temp");
        config.TemperatureCommandTopic.Should().Be("zigbee2mqtt/thermostat/set/temp");
        config.ModeStateTopic.Should().Be("zigbee2mqtt/thermostat/mode");
        config.ModeCommandTopic.Should().Be("zigbee2mqtt/thermostat/set/mode");
        config.Modes.Should().BeEquivalentTo(["heat", "cool", "auto", "off"]);
        config.MinTemp.Should().Be(5);
        config.MaxTemp.Should().Be(35);
        config.TempStep.Should().Be(0.5);
        config.Availability[0].Topic.Should().Be("zigbee2mqtt/bridge/state");
        config.DeviceSourceId.Should().Be("zigbee2mqtt_0x789abc");
    }

    [Fact]
    public void Parse_WithCoverComponent_ParsesSuccessfully()
    {
        var json = @"{
            ""unique_id"": ""cover_blind"",
            ""name"": ""Living Room Blind"",
            ""command_topic"": ""zigbee2mqtt/blind/set/state"",
            ""position_topic"": ""zigbee2mqtt/blind/position"",
            ""set_position_topic"": ""zigbee2mqtt/blind/set/position"",
            ""availability_topic"": ""zigbee2mqtt/bridge/state"",
            ""device"": {
                ""identifiers"": [[""zigbee2mqtt"", ""0xaabbcc""]],
                ""name"": ""Living Room Blind""
            }
        }";

        var config = HaComponentConfig.Parse("cover", "", "blind", json);

        config.Should().NotBeNull();
        config!.ComponentType.Should().Be("cover");
        config.Name.Should().Be("Living Room Blind");
        config.CommandTopic.Should().Be("zigbee2mqtt/blind/set/state");
        config.PositionTopic.Should().Be("zigbee2mqtt/blind/position");
        config.SetPositionTopic.Should().Be("zigbee2mqtt/blind/set/position");
        config.Availability[0].Topic.Should().Be("zigbee2mqtt/bridge/state");
        config.DeviceSourceId.Should().Be("zigbee2mqtt_0xaabbcc");
    }

    [Fact]
    public void Parse_WithLockComponent_ParsesSuccessfully()
    {
        var json = @"{
            ""unique_id"": ""lock_front_door"",
            ""name"": ""Front Door Lock"",
            ""command_topic"": ""zigbee2mqtt/lock/set/state"",
            ""state_topic"": ""zigbee2mqtt/lock/state"",
            ""payload_lock"": ""LOCK"",
            ""payload_unlock"": ""UNLOCK"",
            ""availability_topic"": ""zigbee2mqtt/bridge/state"",
            ""device"": {
                ""identifiers"": [[""zigbee2mqtt"", ""0xddee""]],
                ""name"": ""Front Door Lock""
            }
        }";

        var config = HaComponentConfig.Parse("lock", "", "front_door_lock", json);

        config.Should().NotBeNull();
        config!.ComponentType.Should().Be("lock");
        config.CommandTopic.Should().Be("zigbee2mqtt/lock/set/state");
        config.PayloadLock.Should().Be("LOCK");
        config.PayloadUnlock.Should().Be("UNLOCK");
        config.Availability[0].Topic.Should().Be("zigbee2mqtt/bridge/state");
    }

    [Fact]
    public void Parse_WithFanComponent_ParsesSuccessfully()
    {
        var json = @"{
            ""unique_id"": ""fan_bedroom"",
            ""name"": ""Bedroom Fan"",
            ""command_topic"": ""zigbee2mqtt/fan/set/state"",
            ""state_topic"": ""zigbee2mqtt/fan/state"",
            ""preset_mode_state_topic"": ""zigbee2mqtt/fan/preset_mode"",
            ""preset_mode_command_topic"": ""zigbee2mqtt/fan/set/preset_mode"",
            ""preset_modes"": [""low"", ""medium"", ""high""],
            ""percentage_state_topic"": ""zigbee2mqtt/fan/percentage"",
            ""percentage_command_topic"": ""zigbee2mqtt/fan/set/percentage"",
            ""availability_topic"": ""zigbee2mqtt/bridge/state"",
            ""device"": {
                ""identifiers"": [[""zigbee2mqtt"", ""0xff00""]],
                ""name"": ""Bedroom Fan""
            }
        }";

        var config = HaComponentConfig.Parse("fan", "", "bedroom_fan", json);

        config.Should().NotBeNull();
        config!.ComponentType.Should().Be("fan");
        config.Name.Should().Be("Bedroom Fan");
        config.PresetModes.Should().BeEquivalentTo(["low", "medium", "high"]);
        config.PercentageStateTopic.Should().Be("zigbee2mqtt/fan/percentage");
        config.PercentageCommandTopic.Should().Be("zigbee2mqtt/fan/set/percentage");
        config.Availability[0].Topic.Should().Be("zigbee2mqtt/bridge/state");
    }

    [Fact]
    public void Parse_WithSensorComponent_ParsesSuccessfully()
    {
        var json = @"{
            ""unique_id"": ""sensor_temp"",
            ""name"": ""Temperature Sensor"",
            ""device_class"": ""temperature"",
            ""unit_of_measurement"": ""°C"",
            ""state_topic"": ""zigbee2mqtt/sensor/temperature"",
            ""availability_topic"": ""zigbee2mqtt/bridge/state"",
            ""device"": {
                ""identifiers"": [[""zigbee2mqtt"", ""0x112233""]],
                ""name"": ""Temperature Sensor""
            }
        }";

        var config = HaComponentConfig.Parse("sensor", "", "temp_sensor", json);

        config.Should().NotBeNull();
        config!.ComponentType.Should().Be("sensor");
        config.DeviceClass.Should().Be("temperature");
        config.UnitOfMeasurement.Should().Be("°C");
        config.StateTopic.Should().Be("zigbee2mqtt/sensor/temperature");
    }

    [Fact]
    public void Parse_WithBinarySensorComponent_ParsesSuccessfully()
    {
        var json = @"{
            ""unique_id"": ""binary_sensor_motion"",
            ""name"": ""Motion Detector"",
            ""device_class"": ""motion"",
            ""state_topic"": ""zigbee2mqtt/motion/occupancy"",
            ""payload_on"": ""ON"",
            ""payload_off"": ""OFF"",
            ""availability_topic"": ""zigbee2mqtt/bridge/state"",
            ""device"": {
                ""identifiers"": [[""zigbee2mqtt"", ""0x444555""]],
                ""name"": ""Motion Detector""
            }
        }";

        var config = HaComponentConfig.Parse("binary_sensor", "", "motion_detector", json);

        config.Should().NotBeNull();
        config!.ComponentType.Should().Be("binary_sensor");
        config.DeviceClass.Should().Be("motion");
        config.StateTopic.Should().Be("zigbee2mqtt/motion/occupancy");
        config.PayloadOn.Should().Be("ON");
        config.PayloadOff.Should().Be("OFF");
    }

    [Fact]
    public void Parse_WithEmptyOrNullPayload_ReturnsNull()
    {
        HaComponentConfig.Parse("light", "", "test", "").Should().BeNull();
        HaComponentConfig.Parse("light", "", "test", "null").Should().BeNull();
    }

    [Fact]
    public void Parse_WithInvalidJson_ReturnsNull()
    {
        var json = "{ invalid json }";
        HaComponentConfig.Parse("light", "", "test", json).Should().BeNull();
    }

    [Fact]
    public void Parse_WithDeviceConnectionsIdentifiers_ParsesDeviceSourceId()
    {
        var json = @"{
            ""name"": ""Test Device"",
            ""state_topic"": ""test/state"",
            ""device"": {
                ""connections"": [[""mac"", ""AA:BB:CC:DD:EE:FF""]],
                ""name"": ""Test Device""
            }
        }";

        var config = HaComponentConfig.Parse("switch", "", "test_switch", json);

        config.Should().NotBeNull();
        config!.DeviceSourceId.Should().Be("mac_AA:BB:CC:DD:EE:FF");
    }

    [Fact]
    public void Parse_WithColorTempInKelvin_ConvertsToMireds()
    {
        var json = @"{
            ""unique_id"": ""light_kelvin"",
            ""name"": ""Kelvin Light"",
            ""state_topic"": ""zigbee2mqtt/light/state"",
            ""color_temp_state_topic"": ""zigbee2mqtt/light/color_temp"",
            ""min_color_temp_kelvin"": 2000,
            ""max_color_temp_kelvin"": 6500,
            ""device"": {
                ""identifiers"": [[""zigbee2mqtt"", ""0x999888""]],
                ""name"": ""Kelvin Light""
            }
        }";

        var config = HaComponentConfig.Parse("light", "", "kelvin_light", json);

        config.Should().NotBeNull();
        config!.MinMireds.Should().HaveValue();
        config.MinMireds!.Value.Should().BeGreaterThan(153).And.BeLessThan(155);
        config.MaxMireds.Should().HaveValue();
        config.MaxMireds!.Value.Should().BeGreaterThan(499).And.BeLessThan(501);
    }

    [Fact]
    public void Parse_WithNodeIdInTopicPath_StoresNodeIdAndObjectId()
    {
        var json = @"{
            ""unique_id"": ""test_component"",
            ""name"": ""Test Component"",
            ""state_topic"": ""test/state"",
            ""device"": {
                ""identifiers"": [[""test"", ""device_1""]],
                ""name"": ""Test Device""
            }
        }";

        var config = HaComponentConfig.Parse("switch", "node_1", "object_1", json);

        config.Should().NotBeNull();
        config!.NodeId.Should().Be("node_1");
        config.ObjectId.Should().Be("object_1");
    }

    [Fact]
    public void Parse_WithAvailabilityArray_ParsesFirstAvailabilityTopic()
    {
        var json = @"{
            ""name"": ""Test Device"",
            ""state_topic"": ""test/state"",
            ""availability"": [
                { ""topic"": ""homeassistant/availability/1"" },
                { ""topic"": ""homeassistant/availability/2"" }
            ],
            ""device"": {
                ""identifiers"": [[""test"", ""device_1""]],
                ""name"": ""Test Device""
            }
        }";

        var config = HaComponentConfig.Parse("switch", "", "test_switch", json);

        config.Should().NotBeNull();
        config!.Availability[0].Topic.Should().Be("homeassistant/availability/1");
    }
}
