using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HaMqttDiscovery;
using Xunit;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public class RealPayloadTests
{
    [Fact]
    public void Map_LightWithRgbAndColorTemp_ProducesCorrectLightDevice()
    {
        var json = """
        {
          "brightness": true,
          "color_mode": true,
          "supported_color_modes": ["color_temp", "hs", "rgb", "xy"],
          "effect": true,
          "name": "Living Room Light",
          "command_topic": "homeassistant/light/living_room/set",
          "state_topic": "homeassistant/light/living_room/state",
          "brightness_state_topic": "homeassistant/light/living_room/brightness",
          "brightness_command_topic": "homeassistant/light/living_room/set/brightness",
          "color_temp_state_topic": "homeassistant/light/living_room/color_temp",
          "color_temp_command_topic": "homeassistant/light/living_room/set/color_temp",
          "rgb_state_topic": "homeassistant/light/living_room/rgb",
          "rgb_command_topic": "homeassistant/light/living_room/set/rgb",
          "effect_state_topic": "homeassistant/light/living_room/effect",
          "effect_command_topic": "homeassistant/light/living_room/set/effect",
          "effect_list": ["colorloop", "random", "strobe"],
          "unique_id": "light_living_room_123"
        }
        """;

        var config = HaComponentConfig.Parse("light", "node1", "light1", json);
        config.Should().NotBeNull();

        var device = HaDeviceMapper.Map("light_living_room_123", "Living Room Light", "topic", [config!]);

        device.Should().BeOfType<DiscoveredLightDevice>();
        var light = (DiscoveredLightDevice)device;
        light.Brightness.Should().NotBeNull();
        light.ColorTemperature.Should().NotBeNull();
        light.Color.Should().NotBeNull();

        light.Effect.Should().NotBeNull();
        light.Effect!.AllowedValues.Should().BeEquivalentTo("colorloop", "random", "strobe");
        light.Effect.IsControllable.Should().BeTrue("the light declares an effect_command_topic");
    }

    [Fact]
    public void Map_ClimateWithFanModes_ProducesCorrectClimateDevice()
    {
        var json = """
        {
          "name": "AC",
          "mode_state_topic": "ac/mode",
          "mode_command_topic": "ac/set/mode",
          "modes": ["off", "cool", "heat", "auto"],
          "temperature_state_topic": "ac/target_temp",
          "temperature_command_topic": "ac/set/target_temp",
          "current_temperature_topic": "ac/current_temp",
          "fan_mode_state_topic": "ac/fan_mode",
          "fan_mode_command_topic": "ac/set/fan_mode",
          "fan_modes": ["auto", "low", "medium", "high"],
          "min_temp": 16,
          "max_temp": 30,
          "temp_step": 0.5,
          "unique_id": "climate_ac_1"
        }
        """;

        var config = HaComponentConfig.Parse("climate", "node1", "ac", json);
        config.Should().NotBeNull();

        var device = HaDeviceMapper.Map("climate_ac_1", "AC", "topic", [config!]);

        device.Should().BeOfType<DiscoveredClimateDevice>();
        var climate = (DiscoveredClimateDevice)device;
        climate.Mode.Should().NotBeNull();
        climate.Mode!.AllowedValues.Should().BeEquivalentTo("system_off", "cool", "heat", "auto");
        climate.TargetTemperature.Should().NotBeNull();
        climate.TargetTemperature!.MinValue.Should().Be(16);
        climate.TargetTemperature.MaxValue.Should().Be(30);

        climate.UnmappedProperties.Should().NotBeNull();
        climate.UnmappedProperties!.Should().Contain(p => p.Key == "fan_mode" && p.AllowedValues != null && p.AllowedValues.Contains("medium"));
    }

    [Fact]
    public void Map_CoverWithPosition_ProducesCorrectCoverDevice()
    {
        var json = """
        {
          "name": "Blinds",
          "command_topic": "blinds/set",
          "position_topic": "blinds/position",
          "set_position_topic": "blinds/set_position",
          "payload_open": "OPEN",
          "payload_close": "CLOSE",
          "payload_stop": "STOP",
          "state_open": "open",
          "state_closed": "closed",
          "unique_id": "cover_blinds_1"
        }
        """;

        var config = HaComponentConfig.Parse("cover", "node1", "blinds", json);
        config.Should().NotBeNull();

        var device = HaDeviceMapper.Map("cover_blinds_1", "Blinds", "topic", [config!]);

        device.Should().BeOfType<DiscoveredCoverDevice>();
        var cover = (DiscoveredCoverDevice)device;
        cover.Position.Should().NotBeNull();
        cover.StateControl.Should().NotBeNull();
        cover.StateControl!.AllowedValues.Should().BeEquivalentTo("open", "close", "stop");
    }

    [Fact]
    public void Map_BinarySensorsWithVariousClasses_ProducesTypedCapabilities()
    {
        var doorJson = """
        {
          "name": "Front Door",
          "state_topic": "door/state",
          "device_class": "door",
          "unique_id": "sensor_multi_1"
        }
        """;
        var motionJson = """
        {
          "name": "Motion",
          "state_topic": "motion/state",
          "device_class": "motion",
          "unique_id": "sensor_multi_1"
        }
        """;

        var door = HaComponentConfig.Parse("binary_sensor", "node1", "door", doorJson);
        var motion = HaComponentConfig.Parse("binary_sensor", "node1", "motion", motionJson);

        var device = HaDeviceMapper.Map("sensor_multi_1", "Multi Sensor", "topic", [door!, motion!]);

        device.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)device;

        sensor.MotionDetected.Should().NotBeNull("motion device_class maps to MotionDetected");
        sensor.MotionDetected!.StateKey.Should().Be("motion", "the motion state key is 'motion'");

        sensor.ContactOpen.Should().NotBeNull("door device_class maps to ContactOpen, not UnmappedProperties");
        sensor.ContactOpen!.StateKey.Should().Be("contact", "door/window/opening/garage_door all use 'contact' state key");

        sensor.UnmappedProperties.Should().BeNull(
            "door is a typed capability, so this sensor has no unmapped properties");
    }

    [Fact]
    public void Map_Lock_ProducesCorrectLockDevice()
    {
        var json = """
        {
          "name": "Front Door Lock",
          "command_topic": "lock/set",
          "state_topic": "lock/state",
          "payload_lock": "LOCK",
          "payload_unlock": "UNLOCK",
          "unique_id": "lock_front_1"
        }
        """;

        var config = HaComponentConfig.Parse("lock", "node1", "lock1", json);
        var device = HaDeviceMapper.Map("lock_front_1", "Front Door Lock", "topic", [config!]);

        device.Should().BeOfType<DiscoveredLockDevice>();
        var lockDev = (DiscoveredLockDevice)device;
        lockDev.LockState.AllowedValues.Should().BeEquivalentTo("locked", "unlocked", "jammed");
    }

    [Fact]
    public void Map_Fan_ProducesCorrectFanDevice()
    {
        var json = """
        {
          "name": "Ceiling Fan",
          "state_topic": "fan/state",
          "command_topic": "fan/set",
          "percentage_state_topic": "fan/speed",
          "percentage_command_topic": "fan/set/speed",
          "preset_mode_state_topic": "fan/preset",
          "preset_mode_command_topic": "fan/set/preset",
          "preset_modes": ["auto", "smart", "sleep"],
          "unique_id": "fan_ceiling_1"
        }
        """;

        var config = HaComponentConfig.Parse("fan", "node1", "ceiling_fan", json);
        config.Should().NotBeNull();

        var device = HaDeviceMapper.Map("fan_ceiling_1", "Ceiling Fan", "topic", [config!]);

        device.Should().BeOfType<DiscoveredFanDevice>();
        var fan = (DiscoveredFanDevice)device;
        fan.State.Should().NotBeNull();
        fan.State.IsControllable.Should().BeTrue();
        fan.PresetMode.Should().NotBeNull("the fan declares preset_mode topics with preset_modes");
        fan.PresetMode!.AllowedValues.Should().BeEquivalentTo(["auto", "smart", "sleep"],
            "all vendor presets are carried verbatim in PresetMode (OpenEnum), not dropped");
        fan.FanMode.Should().BeNull("HA fans have no native fan_mode concept — FanMode is null");
    }
}