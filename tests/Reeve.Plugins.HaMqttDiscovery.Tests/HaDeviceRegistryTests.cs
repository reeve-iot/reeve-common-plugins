using Reeve.Plugins.HaMqttDiscovery;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public class HaDeviceRegistryTests
{
    [Fact]
    public void AddOrUpdate_WithLightComponent_ReturnsRegistrationResult()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "light",
            NodeId = "",
            ObjectId = "kitchen_light",
            Name = "Kitchen Light",
            StateTopic = "zigbee2mqtt/kitchen_light/state",
            CommandTopic = "zigbee2mqtt/kitchen_light/set",
            DeviceSourceId = "light_kitchen",
            DeviceName = "Kitchen Light"
        };

        var result = registry.AddOrUpdate(component);

        result.Should().NotBeNull();
        result!.DeviceSourceId.Should().Be("light_kitchen");
        result.DiscoveredDevice.Should().BeOfType<DiscoveredLightDevice>();
        result.NewTopics.Should().Contain("zigbee2mqtt/kitchen_light/state");
    }

    [Fact]
    public void AddOrUpdate_WithAvailabilityTopic_RegistersAvailabilityTopic()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "switch",
            NodeId = "",
            ObjectId = "test_switch",
            StateTopic = "test/state",
            CommandTopic = "test/set",
            Availability = [new("test/availability")],
            DeviceSourceId = "switch_1"
        };

        var result = registry.AddOrUpdate(component);

        result.Should().NotBeNull();
        result!.NewTopics.Should().Contain("test/availability");
        registry.TryGetAvailabilityEntry("test/availability", out var entry).Should().BeTrue();
        entry.Should().NotBeNull();
        entry!.DeviceSourceIds.Should().Contain("switch_1");
    }

    [Fact]
    public void AddOrUpdate_WithClimateComponent_RegistersMultipleTopics()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "climate",
            NodeId = "",
            ObjectId = "thermostat",
            CurrentTemperatureTopic = "zigbee2mqtt/thermostat/current_temp",
            TemperatureStateTopic = "zigbee2mqtt/thermostat/target_temp",
            TemperatureCommandTopic = "zigbee2mqtt/thermostat/set/temp",
            ModeStateTopic = "zigbee2mqtt/thermostat/mode",
            ModeCommandTopic = "zigbee2mqtt/thermostat/set/mode",
            DeviceSourceId = "climate_1"
        };

        var result = registry.AddOrUpdate(component);

        result.Should().NotBeNull();
        result!.NewTopics.Should().Contain("zigbee2mqtt/thermostat/current_temp");
        result.NewTopics.Should().Contain("zigbee2mqtt/thermostat/target_temp");
        result.NewTopics.Should().Contain("zigbee2mqtt/thermostat/mode");
    }

    [Fact]
    public void AddOrUpdate_WithCoverComponent_RegistersCommandRoutes()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "cover",
            NodeId = "",
            ObjectId = "blind",
            CommandTopic = "zigbee2mqtt/blind/set/state",
            PositionTopic = "zigbee2mqtt/blind/position",
            SetPositionTopic = "zigbee2mqtt/blind/set/position",
            PayloadOpen = "OPEN_PAYLOAD",
            PayloadClose = "CLOSE_PAYLOAD",
            DeviceSourceId = "cover_1"
        };

        var result = registry.AddOrUpdate(component);

        result.Should().NotBeNull();
        registry.TryGetCommandRoutes("cover_1", out var routes).Should().BeTrue();
        routes.Should().NotBeNull();

        routes!.Should().ContainKey("state");
        routes["state"].PayloadOn.Should().Be("OPEN_PAYLOAD");
        routes["state"].PayloadOff.Should().Be("CLOSE_PAYLOAD");
        routes.Should().ContainKey("position");
    }

    [Fact]
    public void AddOrUpdate_WithLockComponent_RegistersLockPayloadRoutes()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "lock",
            NodeId = "",
            ObjectId = "front_door",
            CommandTopic = "zigbee2mqtt/lock/set/state",
            StateTopic = "zigbee2mqtt/lock/state",
            PayloadLock = "LOCK",
            PayloadUnlock = "UNLOCK",
            DeviceSourceId = "lock_1"
        };

        var result = registry.AddOrUpdate(component);

        result.Should().NotBeNull();
        registry.TryGetCommandRoutes("lock_1", out var routes).Should().BeTrue();
        routes!["lock_state"].PayloadOn.Should().Be("LOCK");
        routes!["lock_state"].PayloadOff.Should().Be("UNLOCK");
    }

    [Fact]
    public void AddOrUpdate_WithFanComponent_RegistersFanCommandRoutes()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "fan",
            NodeId = "",
            ObjectId = "bedroom_fan",
            CommandTopic = "zigbee2mqtt/fan/set/state",
            StateTopic = "zigbee2mqtt/fan/state",
            PresetModeStateTopic = "zigbee2mqtt/fan/preset_mode",
            PresetModeCommandTopic = "zigbee2mqtt/fan/set/preset_mode",
            PercentageCommandTopic = "zigbee2mqtt/fan/set/percentage",
            DeviceSourceId = "fan_1"
        };

        var result = registry.AddOrUpdate(component);

        result.Should().NotBeNull();
        registry.TryGetCommandRoutes("fan_1", out var routes).Should().BeTrue();
        routes!.Should().ContainKey("state");
        routes!.Should().ContainKey("preset_mode");
        routes!.Should().ContainKey("fan_speed");
    }

    [Fact]
    public void AddOrUpdate_WithSensorComponent_RegistersStateTopicWithDeviceClass()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "sensor",
            NodeId = "",
            ObjectId = "temperature",
            DeviceClass = "temperature",
            StateTopic = "zigbee2mqtt/sensor/temperature",
            DeviceSourceId = "sensor_1"
        };

        var result = registry.AddOrUpdate(component);

        result.Should().NotBeNull();
        registry.TryGetStateEntries("zigbee2mqtt/sensor/temperature", out var entries).Should().BeTrue();
        entries.Should().ContainSingle().Which.StateKey.Should().Be("temperature");
    }

    [Fact]
    public void AddOrUpdate_WithBinarySensorComponent_RegistersBinaryStateEntry()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "binary_sensor",
            NodeId = "",
            ObjectId = "motion",
            DeviceClass = "motion",
            StateTopic = "zigbee2mqtt/motion/state",
            DeviceSourceId = "sensor_motion_1"
        };

        var result = registry.AddOrUpdate(component);

        result.Should().NotBeNull();
        registry.TryGetStateEntries("zigbee2mqtt/motion/state", out var entries).Should().BeTrue();
        entries.Should().ContainSingle().Which.StateKey.Should().Be("motion");
    }

    [Fact]
    public void AddOrUpdate_WithMultipleSwitches_RegistersBothTopics()
    {
        var registry = new HaDeviceRegistry();
        var switch1 = new HaComponentConfig
        {
            ComponentType = "switch",
            NodeId = "",
            ObjectId = "switch_1",
            StateTopic = "zigbee2mqtt/switch/state",
            CommandTopic = "zigbee2mqtt/switch/set",
            DeviceSourceId = "switch_multi"
        };

        var switch2 = new HaComponentConfig
        {
            ComponentType = "switch",
            NodeId = "",
            ObjectId = "switch_2",
            StateTopic = "zigbee2mqtt/switch/state_l2",
            CommandTopic = "zigbee2mqtt/switch/set_l2",
            DeviceSourceId = "switch_multi"
        };

        registry.AddOrUpdate(switch1);
        var result = registry.AddOrUpdate(switch2);

        result.Should().NotBeNull();
        registry.TryGetStateEntries("zigbee2mqtt/switch/state", out var entries1).Should().BeTrue();
        registry.TryGetStateEntries("zigbee2mqtt/switch/state_l2", out var entries2).Should().BeTrue();
        entries1.Should().ContainSingle();
        entries2.Should().ContainSingle();
    }

    [Fact]
    public void AddOrUpdate_WithDuplicateComponent_UpdatesExistingComponent()
    {
        var registry = new HaDeviceRegistry();
        var component1 = new HaComponentConfig
        {
            ComponentType = "light",
            NodeId = "",
            ObjectId = "kitchen_light",
            UniqueId = "light_kitchen_1",
            Name = "Kitchen Light",
            StateTopic = "zigbee2mqtt/kitchen_light/state",
            CommandTopic = "zigbee2mqtt/kitchen_light/set",
            DeviceSourceId = "light_kitchen"
        };

        var component2 = new HaComponentConfig
        {
            ComponentType = "light",
            NodeId = "",
            ObjectId = "kitchen_light",
            UniqueId = "light_kitchen_1",
            Name = "Kitchen Light Updated",
            StateTopic = "zigbee2mqtt/kitchen_light/state",
            CommandTopic = "zigbee2mqtt/kitchen_light/set",
            BrightnessCommandTopic = "zigbee2mqtt/kitchen_light/set/brightness",
            DeviceSourceId = "light_kitchen"
        };

        var result1 = registry.AddOrUpdate(component1);
        var result2 = registry.AddOrUpdate(component2);

        result1.Should().NotBeNull();
        result2.Should().NotBeNull();
        var device = result2!.DiscoveredDevice as DiscoveredLightDevice;
        device.Should().NotBeNull();
        device!.Brightness.Should().NotBeNull();
    }

    [Fact]
    public void Remove_WithValidDeviceSourceId_RemovesDevice()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "switch",
            NodeId = "",
            ObjectId = "test_switch",
            StateTopic = "test/state",
            CommandTopic = "test/set",
            DeviceSourceId = "switch_1"
        };

        registry.AddOrUpdate(component);
        registry.Remove("switch_1");

        registry.TryGetCommandRoutes("switch_1", out var routes).Should().BeFalse();
    }

    [Fact]
    public void TryGetStateEntries_WithValidTopic_ReturnsEntry()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "light",
            NodeId = "",
            ObjectId = "kitchen",
            StateTopic = "zigbee2mqtt/light/state",
            CommandTopic = "zigbee2mqtt/light/set",
            DeviceSourceId = "light_kitchen"
        };

        registry.AddOrUpdate(component);
        var found = registry.TryGetStateEntries("zigbee2mqtt/light/state", out var entries);

        found.Should().BeTrue();
        entries.Should().ContainSingle().Which.DeviceSourceId.Should().Be("light_kitchen");
    }

    [Fact]
    public void TryGetStateEntries_WithInvalidTopic_ReturnsFalse()
    {
        var registry = new HaDeviceRegistry();

        var found = registry.TryGetStateEntries("nonexistent/topic", out var entries);

        found.Should().BeFalse();
        entries.Should().BeEmpty();
    }
}
