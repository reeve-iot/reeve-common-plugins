using Reeve.Plugins.HaMqttDiscovery;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public class HaDeviceMapperTests
{
    [Fact]
    public void Map_WithLightComponent_ReturnLightDevice()
    {
        var light = new HaComponentConfig
        {
            ComponentType = "light",
            NodeId = "",
            ObjectId = "kitchen_light",
            Name = "Kitchen Light",
            StateTopic = "zigbee2mqtt/kitchen_light/state",
            CommandTopic = "zigbee2mqtt/kitchen_light/set",
            BrightnessStateTopic = "zigbee2mqtt/kitchen_light/brightness",
            BrightnessCommandTopic = "zigbee2mqtt/kitchen_light/set/brightness",
            BrightnessScale = 255,
            ColorTempStateTopic = "zigbee2mqtt/kitchen_light/color_temp",
            ColorTempCommandTopic = "zigbee2mqtt/kitchen_light/set/color_temp",
            MinMireds = 150,
            MaxMireds = 500,
            DeviceSourceId = "light_1",
            DeviceName = "Kitchen Light Device"
        };

        var device = HaDeviceMapper.Map("light_1", "Kitchen Light Device", "source/1", [light]);

        device.Should().BeOfType<DiscoveredLightDevice>();
        var lightDevice = (DiscoveredLightDevice)device;
        lightDevice.SourceId.Should().Be("light_1");
        lightDevice.FriendlyName.Should().Be("Kitchen Light Device");
        lightDevice.State.IsControllable.Should().BeTrue();
        lightDevice.Brightness.Should().NotBeNull();
        lightDevice.Brightness!.IsControllable.Should().BeTrue();
        lightDevice.ColorTemperature.Should().NotBeNull();
        lightDevice.ColorTemperature!.IsControllable.Should().BeTrue();
    }

    [Fact]
    public void Map_WithClimateComponent_ReturnClimateDevice()
    {
        var climate = new HaComponentConfig
        {
            ComponentType = "climate",
            NodeId = "",
            ObjectId = "thermostat",
            Name = "Thermostat",
            CurrentTemperatureTopic = "zigbee2mqtt/thermostat/current_temp",
            TemperatureStateTopic = "zigbee2mqtt/thermostat/target_temp",
            TemperatureCommandTopic = "zigbee2mqtt/thermostat/set/temp",
            ModeStateTopic = "zigbee2mqtt/thermostat/mode",
            ModeCommandTopic = "zigbee2mqtt/thermostat/set/mode",
            Modes = ["heat", "cool", "auto", "off"],
            MinTemp = 5,
            MaxTemp = 35,
            TempStep = 0.5,
            DeviceSourceId = "climate_1",
            DeviceName = "Bedroom Thermostat"
        };

        var device = HaDeviceMapper.Map("climate_1", "Bedroom Thermostat", "source/1", [climate]);

        device.Should().BeOfType<DiscoveredClimateDevice>();
        var climateDevice = (DiscoveredClimateDevice)device;
        climateDevice.CurrentTemperature.Should().NotBeNull();
        climateDevice.TargetTemperature.Should().NotBeNull();
        climateDevice.TargetTemperature!.IsControllable.Should().BeTrue();
        climateDevice.Mode.Should().NotBeNull();
        climateDevice.Mode!.IsControllable.Should().BeTrue();
        climateDevice.Mode.AllowedValues.Should().BeEquivalentTo(["heat", "cool", "auto", "system_off"]);
    }

    [Fact]
    public void Map_WithCoverComponent_ReturnCoverDevice()
    {
        var cover = new HaComponentConfig
        {
            ComponentType = "cover",
            NodeId = "",
            ObjectId = "blind",
            Name = "Blind",
            CommandTopic = "zigbee2mqtt/blind/set/state",
            PositionTopic = "zigbee2mqtt/blind/position",
            SetPositionTopic = "zigbee2mqtt/blind/set/position",
            DeviceSourceId = "cover_1",
            DeviceName = "Living Room Blind"
        };

        var device = HaDeviceMapper.Map("cover_1", "Living Room Blind", "source/1", [cover]);

        device.Should().BeOfType<DiscoveredCoverDevice>();
        var coverDevice = (DiscoveredCoverDevice)device;
        coverDevice.Position.IsControllable.Should().BeTrue();
        coverDevice.Position.MinValue.Should().Be(0);
        coverDevice.Position.MaxValue.Should().Be(100);
        coverDevice.StateControl.Should().NotBeNull();
        coverDevice.StateControl!.IsControllable.Should().BeTrue();
        coverDevice.StateControl.AllowedValues.Should().BeEquivalentTo(["open", "close", "stop"]);
    }

    [Fact]
    public void Map_WithLockComponent_ReturnLockDevice()
    {
        var lock_ = new HaComponentConfig
        {
            ComponentType = "lock",
            NodeId = "",
            ObjectId = "front_door",
            Name = "Front Door Lock",
            CommandTopic = "zigbee2mqtt/lock/set/state",
            StateTopic = "zigbee2mqtt/lock/state",
            PayloadLock = "LOCK",
            PayloadUnlock = "UNLOCK",
            DeviceSourceId = "lock_1",
            DeviceName = "Front Door Lock Device"
        };

        var device = HaDeviceMapper.Map("lock_1", "Front Door Lock Device", "source/1", [lock_]);

        device.Should().BeOfType<DiscoveredLockDevice>();
        var lockDevice = (DiscoveredLockDevice)device;
        lockDevice.LockState.IsControllable.Should().BeTrue();
        lockDevice.LockState.AllowedValues.Should().Contain("locked");
        lockDevice.LockState.AllowedValues.Should().Contain("unlocked");
        lockDevice.LockState.AllowedValues.Should().Contain("jammed");
    }

    [Fact]
    public void Map_WithFanComponent_ReturnFanDevice()
    {
        var fan = new HaComponentConfig
        {
            ComponentType = "fan",
            NodeId = "",
            ObjectId = "bedroom_fan",
            Name = "Bedroom Fan",
            CommandTopic = "zigbee2mqtt/fan/set/state",
            StateTopic = "zigbee2mqtt/fan/state",
            PresetModeStateTopic = "zigbee2mqtt/fan/preset_mode",
            PresetModeCommandTopic = "zigbee2mqtt/fan/set/preset_mode",
            PresetModes = ["low", "medium", "high"],
            DeviceSourceId = "fan_1",
            DeviceName = "Bedroom Fan"
        };

        var device = HaDeviceMapper.Map("fan_1", "Bedroom Fan", "source/1", [fan]);

        device.Should().BeOfType<DiscoveredFanDevice>();
        var fanDevice = (DiscoveredFanDevice)device;
        fanDevice.State.IsControllable.Should().BeTrue();
        fanDevice.PresetMode.Should().NotBeNull("the fan declares preset_mode_command_topic with preset_modes");
        fanDevice.PresetMode!.IsControllable.Should().BeTrue("the fan has a PresetModeCommandTopic");
        fanDevice.PresetMode.AllowedValues.Should().BeEquivalentTo(["low", "medium", "high"]);
        fanDevice.FanMode.Should().BeNull("HA fans have no native fan_mode concept — FanMode is null");
    }

    [Fact]
    public void Map_WithTemperatureSensor_ReturnSensorDevice()
    {
        var sensor = new HaComponentConfig
        {
            ComponentType = "sensor",
            NodeId = "",
            ObjectId = "temperature",
            Name = "Temperature Sensor",
            DeviceClass = "temperature",
            UnitOfMeasurement = "°C",
            StateTopic = "zigbee2mqtt/sensor/temperature",
            DeviceSourceId = "sensor_1",
            DeviceName = "Temperature Sensor"
        };

        var device = HaDeviceMapper.Map("sensor_1", "Temperature Sensor", "source/1", [sensor]);

        device.Should().BeOfType<DiscoveredSensorDevice>();
        var sensorDevice = (DiscoveredSensorDevice)device;
        sensorDevice.Temperature.Should().NotBeNull();
        sensorDevice.Temperature!.DisplayName.Should().Be("Temperature");
        sensorDevice.Temperature.Unit.Should().Be("°C");
        sensorDevice.Temperature.IsControllable.Should().BeFalse();
    }

    [Fact]
    public void Map_WithMultipleSensors_ReturnSensorDeviceWithAllSensors()
    {
        var components = new[]
        {
            new HaComponentConfig
            {
                ComponentType = "sensor",
                NodeId = "",
                ObjectId = "temperature",
                DeviceClass = "temperature",
                UnitOfMeasurement = "°C",
                StateTopic = "zigbee2mqtt/sensor/temperature",
                DeviceSourceId = "sensor_1"
            },
            new HaComponentConfig
            {
                ComponentType = "sensor",
                NodeId = "",
                ObjectId = "humidity",
                DeviceClass = "humidity",
                UnitOfMeasurement = "%",
                StateTopic = "zigbee2mqtt/sensor/humidity",
                DeviceSourceId = "sensor_1"
            },
            new HaComponentConfig
            {
                ComponentType = "binary_sensor",
                NodeId = "",
                ObjectId = "battery_low",
                DeviceClass = "battery",
                StateTopic = "zigbee2mqtt/sensor/battery_low",
                DeviceSourceId = "sensor_1"
            }
        };

        var device = HaDeviceMapper.Map("sensor_1", "Environmental Sensor", "source/1", components);

        device.Should().BeOfType<DiscoveredSensorDevice>();
        var sensorDevice = (DiscoveredSensorDevice)device;
        sensorDevice.Temperature.Should().NotBeNull();
        sensorDevice.Humidity.Should().NotBeNull();
        sensorDevice.BatteryLow.Should().NotBeNull();
    }

    [Fact]
    public void Map_WithMotionBinarySensor_ReturnSensorDeviceWithMotion()
    {
        var components = new[]
        {
            new HaComponentConfig
            {
                ComponentType = "binary_sensor",
                NodeId = "",
                ObjectId = "motion",
                DeviceClass = "motion",
                StateTopic = "zigbee2mqtt/motion/state",
                DeviceSourceId = "motion_1"
            }
        };

        var device = HaDeviceMapper.Map("motion_1", "Motion Sensor", "source/1", components);

        device.Should().BeOfType<DiscoveredSensorDevice>();
        var sensorDevice = (DiscoveredSensorDevice)device;
        sensorDevice.MotionDetected.Should().NotBeNull();
        sensorDevice.MotionDetected!.StateKey.Should().Be("motion");
    }

    [Fact]
    public void Map_WithSmokeBinarySensor_ReturnSmokeCoDetectorDevice()
    {
        var components = new[]
        {
            new HaComponentConfig
            {
                ComponentType = "binary_sensor",
                NodeId = "",
                ObjectId = "smoke",
                DeviceClass = "smoke",
                StateTopic = "zigbee2mqtt/smoke/state",
                DeviceSourceId = "smoke_1"
            }
        };

        var device = HaDeviceMapper.Map("smoke_1", "Smoke Detector", "source/1", components);

        device.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>();
        var smokeDevice = (DiscoveredSmokeCoDetectorDevice)device;
        smokeDevice.Smoke!.IsControllable.Should().BeFalse();
        smokeDevice.CarbonMonoxide.Should().BeNull("a smoke-only device declares no CO slot");
    }

    [Fact]
    public void Map_WithCOBinarySensor_ReturnSmokeCoDetectorDevice()
    {
        var components = new[]
        {
            new HaComponentConfig
            {
                ComponentType = "binary_sensor",
                NodeId = "",
                ObjectId = "carbon_monoxide",
                DeviceClass = "carbon_monoxide",
                StateTopic = "zigbee2mqtt/co/state",
                DeviceSourceId = "co_1"
            }
        };

        var device = HaDeviceMapper.Map("co_1", "CO Detector", "source/1", components);

        device.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>();
        var coDevice = (DiscoveredSmokeCoDetectorDevice)device;
        coDevice.CarbonMonoxide!.IsControllable.Should().BeFalse();
        coDevice.Smoke.Should().BeNull("a CO-only device declares no smoke slot");
    }

    [Fact]
    public void Map_WithSwitchAndPowerSensors_ReturnOutletDevice()
    {
        var components = new[]
        {
            new HaComponentConfig
            {
                ComponentType = "switch",
                NodeId = "",
                ObjectId = "switch_1",
                StateTopic = "zigbee2mqtt/outlet/state",
                CommandTopic = "zigbee2mqtt/outlet/set",
                DeviceSourceId = "outlet_1"
            },
            new HaComponentConfig
            {
                ComponentType = "sensor",
                NodeId = "",
                ObjectId = "power",
                DeviceClass = "power",
                UnitOfMeasurement = "W",
                StateTopic = "zigbee2mqtt/outlet/power",
                DeviceSourceId = "outlet_1"
            },
            new HaComponentConfig
            {
                ComponentType = "sensor",
                NodeId = "",
                ObjectId = "energy",
                DeviceClass = "energy",
                UnitOfMeasurement = "kWh",
                StateTopic = "zigbee2mqtt/outlet/energy",
                DeviceSourceId = "outlet_1"
            }
        };

        var device = HaDeviceMapper.Map("outlet_1", "Smart Outlet", "source/1", components, new Dictionary<string, int> { ["switch_1"] = 1 });

        device.Should().BeOfType<DiscoveredOutletDevice>();
        var outletDevice = (DiscoveredOutletDevice)device;
        outletDevice.PowerWatts.Should().NotBeNull();
        outletDevice.EnergyKWh.Should().NotBeNull();
        outletDevice.Channels.Should().HaveCount(1);
    }

    [Fact]
    public void Map_WithMultipleSwitches_ReturnSwitchDeviceWithChannels()
    {
        var components = new[]
        {
            new HaComponentConfig
            {
                ComponentType = "switch",
                NodeId = "",
                ObjectId = "switch_1",
                StateTopic = "zigbee2mqtt/switch/state",
                CommandTopic = "zigbee2mqtt/switch/set",
                DeviceSourceId = "switch_multi"
            },
            new HaComponentConfig
            {
                ComponentType = "switch",
                NodeId = "",
                ObjectId = "switch_2",
                StateTopic = "zigbee2mqtt/switch/state_l2",
                CommandTopic = "zigbee2mqtt/switch/set_l2",
                DeviceSourceId = "switch_multi"
            }
        };

        var device = HaDeviceMapper.Map("switch_multi", "Multi Switch", "source/1", components, new Dictionary<string, int> { ["switch_1"] = 1, ["switch_2"] = 2 });

        device.Should().BeOfType<DiscoveredSwitchDevice>();
        var switchDevice = (DiscoveredSwitchDevice)device;
        switchDevice.Channels.Should().HaveCount(2);
        switchDevice.Channels.First().Index.Should().Be(1);
        switchDevice.Channels.Last().Index.Should().Be(2);
    }

    [Fact]
    public void Registry_AddingSwitchInMiddle_PreservesExistingChannelNumbers()
    {
        var registry = new HaDeviceRegistry();
        HaComponentConfig Switch(string id) => new()
        {
            ComponentType = "switch", NodeId = "", ObjectId = id, UniqueId = id,
            StateTopic = $"device/{id}/state", DeviceSourceId = "stable"
        };
        registry.AddOrUpdate(Switch("a"));
        registry.AddOrUpdate(Switch("c"));
        registry.AddOrUpdate(Switch("b"));
        registry.TryGetDiscoveredDevice("stable", out var discovered).Should().BeTrue();
        ((DiscoveredSwitchDevice)discovered!).Channels.Select(c => (c.Name, c.Index))
            .Should().Contain(("Channel 1", 1)).And.Contain(("Channel 2", 2));
        ((DiscoveredSwitchDevice)discovered).Channels.Single(c => c.Name == "Channel 2").Index.Should().Be(2);
    }

    [Fact]
    public void Map_WithUnknownComponent_ReturnsSensorWithItsStateAsProperty()
    {
        var component = new HaComponentConfig
        {
            ComponentType = "unsupported_type",
            NodeId = "",
            ObjectId = "unknown",
            StateTopic = "zigbee2mqtt/unknown/state",
            DeviceSourceId = "unknown_1"
        };

        var device = HaDeviceMapper.Map("unknown_1", "Unknown Device", "source/1", [component]);

        device.Should().BeOfType<DiscoveredSensorDevice>().Which.UnmappedProperties.Should().ContainSingle().Which.Key.Should().Be("unknown");
    }

    [Fact]
    public void Map_WithUnknownComponentWithoutState_ReturnsUnknownDevice()
    {
        var button = new HaComponentConfig { ComponentType = "button", ObjectId = "push", CommandTopic = "push/set" };

        HaDeviceMapper.Map("push", "Push", "source/1", [button]).Should().BeOfType<DiscoveredUnknownDevice>();
    }

    [Fact]
    public void GetStateKey_WithLightComponent_ReturnsObjectId()
    {
        var light = new HaComponentConfig
        {
            ComponentType = "light",
            ObjectId = "kitchen"
        };

        HaDeviceMapper.GetStateKey(light).Should().Be("kitchen");
    }

    [Fact]
    public void GetStateKey_WithMotionBinarySensor_ReturnsMotion()
    {
        var sensor = new HaComponentConfig
        {
            ComponentType = "binary_sensor",
            DeviceClass = "motion",
            ObjectId = "motion_1"
        };

        HaDeviceMapper.GetStateKey(sensor).Should().Be("motion");
    }

    [Fact]
    public void GetStateKey_WithTemperatureSensor_ReturnsTemperature()
    {
        var sensor = new HaComponentConfig
        {
            ComponentType = "sensor",
            DeviceClass = "temperature",
            ObjectId = "temp_1"
        };

        HaDeviceMapper.GetStateKey(sensor).Should().Be("temperature");
    }

    [Fact]
    public void GetStateKey_WithSmokeBinarySensor_ReturnsSmoke()
    {
        var sensor = new HaComponentConfig
        {
            ComponentType = "binary_sensor",
            DeviceClass = "smoke",
            ObjectId = "smoke_1"
        };

        HaDeviceMapper.GetStateKey(sensor).Should().Be("smoke");
    }
}
