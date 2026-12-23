using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public class AvailabilityAndHealthTests
{
    [Fact]
    public void Parse_WithAvailabilityTopic_ParsesSuccessfully()
    {
        var json = @"{
            ""unique_id"": ""test_device"",
            ""name"": ""Test Device"",
            ""state_topic"": ""test/state"",
            ""command_topic"": ""test/set"",
            ""availability_topic"": ""test/availability"",
            ""device"": {
                ""identifiers"": [[""test"", ""device_1""]],
                ""name"": ""Test Device""
            }
        }";

        var config = HaComponentConfig.Parse("switch", "", "test_switch", json);

        config.Should().NotBeNull();
        config!.Availability[0].Topic.Should().Be("test/availability");
    }

    [Fact]
    public void Parse_WithAvailabilityArray_ExtractsFirstTopic()
    {
        var json = @"{
            ""name"": ""Device with Multi-Availability"",
            ""state_topic"": ""test/state"",
            ""availability"": [
                {
                    ""topic"": ""device/availability"",
                    ""value_template"": ""{{ value_json.available }}""
                },
                {
                    ""topic"": ""bridge/state""
                }
            ],
            ""device"": {
                ""identifiers"": [[""test"", ""device_2""]],
                ""name"": ""Device 2""
            }
        }";

        var config = HaComponentConfig.Parse("light", "", "light_device", json);

        config.Should().NotBeNull();
        config!.Availability[0].Topic.Should().Be("device/availability");
    }

    [Fact]
    public void Registry_WithAvailabilityTopic_RegistersAvailabilityEntry()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "switch",
            NodeId = "",
            ObjectId = "device_switch",
            StateTopic = "zigbee2mqtt/device/state",
            CommandTopic = "zigbee2mqtt/device/set",
            Availability = [new("zigbee2mqtt/bridge/state")],
            DeviceSourceId = "switch_device"
        };

        var result = registry.AddOrUpdate(component);

        result.Should().NotBeNull();
        result!.NewTopics.Should().Contain("zigbee2mqtt/bridge/state");

        registry.TryGetAvailabilityEntry("zigbee2mqtt/bridge/state", out var entry).Should().BeTrue();
        entry.Should().NotBeNull();
        entry!.DeviceSourceIds.Should().Contain("switch_device");
    }

    [Fact]
    public void Registry_WithMultipleDevicesShareAvailabilityTopic_RegistersBothDevices()
    {
        var registry = new HaDeviceRegistry();
        var availTopic = "zigbee2mqtt/bridge/state";

        var component1 = new HaComponentConfig
        {
            ComponentType = "light",
            NodeId = "",
            ObjectId = "light_1",
            StateTopic = "zigbee2mqtt/light_1/state",
            CommandTopic = "zigbee2mqtt/light_1/set",
            Availability = [new(availTopic)],
            DeviceSourceId = "light_1"
        };

        var component2 = new HaComponentConfig
        {
            ComponentType = "switch",
            NodeId = "",
            ObjectId = "switch_1",
            StateTopic = "zigbee2mqtt/switch_1/state",
            CommandTopic = "zigbee2mqtt/switch_1/set",
            Availability = [new(availTopic)],
            DeviceSourceId = "switch_1"
        };

        registry.AddOrUpdate(component1);
        registry.AddOrUpdate(component2);

        registry.TryGetAvailabilityEntry(availTopic, out var entry).Should().BeTrue();
        entry.Should().NotBeNull();
        entry!.DeviceSourceIds.Should().Contain("light_1");
        entry!.DeviceSourceIds.Should().Contain("switch_1");
    }

    [Fact]
    public void Parse_WithoutAvailabilityTopic_AvailabilityTopicIsNull()
    {
        var json = @"{
            ""name"": ""Simple Device"",
            ""state_topic"": ""test/state"",
            ""device"": {
                ""identifiers"": [[""test"", ""simple""]],
                ""name"": ""Simple Device""
            }
        }";

        var config = HaComponentConfig.Parse("switch", "", "simple_switch", json);

        config.Should().NotBeNull();
        config!.Availability.Should().BeEmpty();
    }

    [Fact]
    public void ComponentWithAvailability_MultipleDeviceTypes_AllRegisterAvailability()
    {
        var registry = new HaDeviceRegistry();
        var availTopic = "custom/availability";
        var deviceTypes = new[] { "light", "switch", "climate", "cover", "lock", "fan" };

        foreach (var type in deviceTypes)
        {
            var component = new HaComponentConfig
            {
                ComponentType = type,
                NodeId = "",
                ObjectId = $"{type}_1",
                StateTopic = $"test/{type}/state",
                CommandTopic = $"test/{type}/set",
                Availability = [new(availTopic)],
                DeviceSourceId = $"{type}_device"
            };

            registry.AddOrUpdate(component);
        }

        registry.TryGetAvailabilityEntry(availTopic, out var entry).Should().BeTrue();
        entry.Should().NotBeNull();
    }

    [Fact]
    public void Registry_WithAvailabilityTopicAndStateTopic_SubscribesToBoth()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "sensor",
            NodeId = "",
            ObjectId = "temperature",
            DeviceClass = "temperature",
            StateTopic = "zigbee2mqtt/sensor/temperature",
            Availability = [new("zigbee2mqtt/bridge/state")],
            DeviceSourceId = "sensor_temp"
        };

        var result = registry.AddOrUpdate(component);

        result.Should().NotBeNull();
        result!.NewTopics.Should().Contain("zigbee2mqtt/sensor/temperature");
        result.NewTopics.Should().Contain("zigbee2mqtt/bridge/state");
    }

    [Fact]
    public void TryGetAvailabilityEntry_WithValidTopic_ReturnsEntry()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "switch",
            NodeId = "",
            ObjectId = "test_switch",
            StateTopic = "test/state",
            Availability = [new("test/online")],
            DeviceSourceId = "switch_1"
        };

        registry.AddOrUpdate(component);
        var found = registry.TryGetAvailabilityEntry("test/online", out var entry);

        found.Should().BeTrue();
        entry.Should().NotBeNull();
        entry!.DeviceSourceIds.Should().Contain("switch_1");
    }

    [Fact]
    public void TryGetAvailabilityEntry_WithInvalidTopic_ReturnsFalse()
    {
        var registry = new HaDeviceRegistry();

        var found = registry.TryGetAvailabilityEntry("nonexistent/availability", out var entry);

        found.Should().BeFalse();
        entry.Should().BeNull();
    }

    [Fact]
    public void ComponentWithoutCommandTopic_AvailabilityStillRegistered()
    {
        var registry = new HaDeviceRegistry();
        var component = new HaComponentConfig
        {
            ComponentType = "sensor",
            NodeId = "",
            ObjectId = "read_only_sensor",
            StateTopic = "zigbee2mqtt/sensor/value",
            Availability = [new("zigbee2mqtt/bridge/state")],
            DeviceSourceId = "sensor_readonly"
        };

        var result = registry.AddOrUpdate(component);

        result.Should().NotBeNull();
        result!.NewTopics.Should().Contain("zigbee2mqtt/bridge/state");
        registry.TryGetAvailabilityEntry("zigbee2mqtt/bridge/state", out var entry).Should().BeTrue();
    }
}
