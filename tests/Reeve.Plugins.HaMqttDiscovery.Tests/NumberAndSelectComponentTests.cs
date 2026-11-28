using Reeve.Plugins.HaMqttDiscovery;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public class NumberComponentTests
{
    [Fact]
    public void Parse_WithNumberComponent_ParsesSuccessfully()
    {
        var json = @"{
            ""unique_id"": ""number_brightness"",
            ""name"": ""Custom Brightness"",
            ""device_class"": null,
            ""unit_of_measurement"": ""%"",
            ""state_topic"": ""zigbee2mqtt/device/brightness"",
            ""command_topic"": ""zigbee2mqtt/device/set/brightness"",
            ""min"": 0,
            ""max"": 100,
            ""step"": 1,
            ""availability_topic"": ""zigbee2mqtt/bridge/state"",
            ""device"": {
                ""identifiers"": [[""zigbee2mqtt"", ""0xaabbcc""]],
                ""name"": ""Custom Device""
            }
        }";

        var config = HaComponentConfig.Parse("number", "", "brightness", json);

        config.Should().NotBeNull();
        config!.ComponentType.Should().Be("number");
        config.Name.Should().Be("Custom Brightness");
        config.MinValue.Should().Be(0);
        config.MaxValue.Should().Be(100);
        config.Step.Should().Be(1);
        config.UnitOfMeasurement.Should().Be("%");
        config.StateTopic.Should().Be("zigbee2mqtt/device/brightness");
        config.CommandTopic.Should().Be("zigbee2mqtt/device/set/brightness");
    }

    [Fact]
    public void Map_WithNumberComponent_ReturnUnknownDeviceWithNumberControl()
    {
        var number = new HaComponentConfig
        {
            ComponentType = "number",
            NodeId = "",
            ObjectId = "brightness",
            Name = "Brightness",
            MinValue = 0,
            MaxValue = 100,
            Step = 1,
            UnitOfMeasurement = "%",
            StateTopic = "zigbee2mqtt/device/brightness",
            CommandTopic = "zigbee2mqtt/device/set/brightness",
            DeviceSourceId = "device_1",
            DeviceName = "Custom Device"
        };

        var device = HaDeviceMapper.Map("device_1", "Custom Device", "source/1", [number]);

        device.Should().BeOfType<DiscoveredUnknownDevice>();
        var unknownDevice = (DiscoveredUnknownDevice)device;
        unknownDevice.UnmappedProperties.Should().NotBeNull();
        unknownDevice.UnmappedProperties.Should().HaveCount(1);
        var brightnessProp = unknownDevice.UnmappedProperties!.First();
        brightnessProp.Key.Should().Be("brightness");
        brightnessProp.ValueType.Should().Be("number");
        brightnessProp.IsControllable.Should().BeTrue();
        brightnessProp.Unit.Should().Be("%");
        brightnessProp.Description.Should().Contain("min=0");
        brightnessProp.Description.Should().Contain("max=100");
        brightnessProp.Description.Should().Contain("step=1");
    }

    [Fact]
    public void Registry_WithNumberComponent_RegistersCommandRoute()
    {
        var registry = new HaDeviceRegistry();
        var number = new HaComponentConfig
        {
            ComponentType = "number",
            NodeId = "",
            ObjectId = "temperature_offset",
            Name = "Temperature Offset",
            MinValue = -10,
            MaxValue = 10,
            Step = 0.1,
            StateTopic = "zigbee2mqtt/sensor/temp_offset",
            CommandTopic = "zigbee2mqtt/sensor/set/temp_offset",
            DeviceSourceId = "sensor_1"
        };

        var result = registry.AddOrUpdate(number);

        result.Should().NotBeNull();
        registry.TryGetCommandRoutes("sensor_1", out var routes).Should().BeTrue();
        routes!.Should().ContainKey("temperature_offset");
        routes!["temperature_offset"].CommandTopic.Should().Be("zigbee2mqtt/sensor/set/temp_offset");
    }

    [Fact]
    public void GetStateKey_WithNumberComponent_ReturnsObjectId()
    {
        var number = new HaComponentConfig
        {
            ComponentType = "number",
            ObjectId = "custom_value"
        };

        HaDeviceMapper.GetStateKey(number).Should().Be("custom_value");
    }
}

public class SelectComponentTests
{
    [Fact]
    public void Parse_WithSelectComponent_ParsesSuccessfully()
    {
        var json = @"{
            ""unique_id"": ""select_preset"",
            ""name"": ""Preset Mode"",
            ""state_topic"": ""zigbee2mqtt/device/preset"",
            ""command_topic"": ""zigbee2mqtt/device/set/preset"",
            ""options"": [""eco"", ""comfort"", ""boost""],
            ""availability_topic"": ""zigbee2mqtt/bridge/state"",
            ""device"": {
                ""identifiers"": [[""zigbee2mqtt"", ""0xddee""]],
                ""name"": ""Select Device""
            }
        }";

        var config = HaComponentConfig.Parse("select", "", "preset_mode", json);

        config.Should().NotBeNull();
        config!.ComponentType.Should().Be("select");
        config.Name.Should().Be("Preset Mode");
        config.Options.Should().BeEquivalentTo(["eco", "comfort", "boost"]);
        config.StateTopic.Should().Be("zigbee2mqtt/device/preset");
        config.CommandTopic.Should().Be("zigbee2mqtt/device/set/preset");
    }

    [Fact]
    public void Map_WithSelectComponent_ReturnUnknownDeviceWithSelectControl()
    {
        var select = new HaComponentConfig
        {
            ComponentType = "select",
            NodeId = "",
            ObjectId = "operation_mode",
            Name = "Operation Mode",
            Options = ["heat", "cool", "dry", "auto"],
            StateTopic = "zigbee2mqtt/device/mode",
            CommandTopic = "zigbee2mqtt/device/set/mode",
            DeviceSourceId = "device_1",
            DeviceName = "Climate Device"
        };

        var device = HaDeviceMapper.Map("device_1", "Climate Device", "source/1", [select]);

        device.Should().BeOfType<DiscoveredUnknownDevice>();
        var unknownDevice = (DiscoveredUnknownDevice)device;
        unknownDevice.UnmappedProperties.Should().NotBeNull();
        unknownDevice.UnmappedProperties.Should().HaveCount(1);
        var modeProp = unknownDevice.UnmappedProperties!.First();
        modeProp.Key.Should().Be("operation_mode");
        modeProp.ValueType.Should().Be("select");
        modeProp.IsControllable.Should().BeTrue();
        modeProp.AllowedValues.Should().BeEquivalentTo(["heat", "cool", "dry", "auto"]);
    }

    [Fact]
    public void Registry_WithSelectComponent_RegistersCommandRoute()
    {
        var registry = new HaDeviceRegistry();
        var select = new HaComponentConfig
        {
            ComponentType = "select",
            NodeId = "",
            ObjectId = "effect",
            Name = "Effect",
            Options = ["off", "solid", "blink", "breathe"],
            StateTopic = "zigbee2mqtt/light/effect",
            CommandTopic = "zigbee2mqtt/light/set/effect",
            DeviceSourceId = "light_1"
        };

        var result = registry.AddOrUpdate(select);

        result.Should().NotBeNull();
        registry.TryGetCommandRoutes("light_1", out var routes).Should().BeTrue();
        routes!.Should().ContainKey("effect");
        routes!["effect"].CommandTopic.Should().Be("zigbee2mqtt/light/set/effect");
    }

    [Fact]
    public void GetStateKey_WithSelectComponent_ReturnsObjectId()
    {
        var select = new HaComponentConfig
        {
            ComponentType = "select",
            ObjectId = "theme"
        };

        HaDeviceMapper.GetStateKey(select).Should().Be("theme");
    }
}

public class NumberAndSelectComponentCombinedTests
{
    [Fact]
    public void Map_WithMultipleNumbersAndSelects_ReturnUnknownDeviceWithAllControls()
    {
        var components = new[]
        {
            new HaComponentConfig
            {
                ComponentType = "number",
                NodeId = "",
                ObjectId = "brightness",
                Name = "Brightness",
                MinValue = 0,
                MaxValue = 100,
                Step = 1,
                StateTopic = "zigbee2mqtt/light/brightness",
                CommandTopic = "zigbee2mqtt/light/set/brightness",
                DeviceSourceId = "light_advanced"
            },
            new HaComponentConfig
            {
                ComponentType = "number",
                NodeId = "",
                ObjectId = "color_temp",
                Name = "Color Temperature",
                MinValue = 150,
                MaxValue = 500,
                Step = 1,
                StateTopic = "zigbee2mqtt/light/color_temp",
                CommandTopic = "zigbee2mqtt/light/set/color_temp",
                DeviceSourceId = "light_advanced"
            },
            new HaComponentConfig
            {
                ComponentType = "select",
                NodeId = "",
                ObjectId = "effect",
                Name = "Effect",
                Options = ["none", "fade", "strobe"],
                StateTopic = "zigbee2mqtt/light/effect",
                CommandTopic = "zigbee2mqtt/light/set/effect",
                DeviceSourceId = "light_advanced"
            }
        };

        var device = HaDeviceMapper.Map("light_advanced", "Advanced Light", "source/1", components);

        device.Should().BeOfType<DiscoveredUnknownDevice>();
        var unknownDevice = (DiscoveredUnknownDevice)device;
        unknownDevice.UnmappedProperties.Should().NotBeNull();
        unknownDevice.UnmappedProperties.Should().HaveCount(3);

        var props = unknownDevice.UnmappedProperties!.ToList();
        props.Should().Contain(p => p.Key == "brightness" && p.ValueType == "number");
        props.Should().Contain(p => p.Key == "color_temp" && p.ValueType == "number");
        props.Should().Contain(p => p.Key == "effect" && p.ValueType == "select");
    }

    [Fact]
    public void Registry_WithNumberAndSelectComponents_RegistersAllTopics()
    {
        var registry = new HaDeviceRegistry();
        var components = new[]
        {
            new HaComponentConfig
            {
                ComponentType = "number",
                NodeId = "",
                ObjectId = "level",
                StateTopic = "test/level",
                CommandTopic = "test/set/level",
                DeviceSourceId = "device_multi"
            },
            new HaComponentConfig
            {
                ComponentType = "select",
                NodeId = "",
                ObjectId = "mode",
                Options = ["a", "b"],
                StateTopic = "test/mode",
                CommandTopic = "test/set/mode",
                DeviceSourceId = "device_multi"
            }
        };

        registry.AddOrUpdate(components[0]);
        var result = registry.AddOrUpdate(components[1]);

        result.Should().NotBeNull();
        result!.NewTopics.Should().Contain("test/mode");

        registry.TryGetStateEntries("test/level", out _).Should().BeTrue();
        registry.TryGetStateEntries("test/mode", out _).Should().BeTrue();
        registry.TryGetCommandRoutes("device_multi", out var routes).Should().BeTrue();
        routes!.Should().ContainKey("level");
        routes!.Should().ContainKey("mode");
    }
}
