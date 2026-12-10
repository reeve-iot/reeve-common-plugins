using AwesomeAssertions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class StateKeyByDeviceClassTests
{
    [Theory]
    [InlineData("binary_sensor", "occupancy", "occupancy")]
    [InlineData("binary_sensor", "presence", "presence")]
    [InlineData("binary_sensor", "moisture", "moisture")]
    [InlineData("binary_sensor", "vibration", "vibration")]
    [InlineData("binary_sensor", "tamper", "tamper")]
    [InlineData("binary_sensor", "battery", "battery_low")]
    [InlineData("sensor", "illuminance", "illuminance")]
    [InlineData("sensor", "current", "current")]
    [InlineData("sensor", "battery", "battery")]
    [InlineData("sensor", "carbon_dioxide", "carbon_dioxide")]
    [InlineData("sensor", "volatile_organic_compounds", "volatile_organic_compounds")]
    [InlineData("sensor", "sound_pressure", "sound_pressure")]
    [InlineData("climate", null, "system_mode")]
    [InlineData("cover", null, "state")]
    [InlineData("fan", null, "state")]
    public void The_state_key_follows_the_component_type_and_device_class(string componentType, string? deviceClass, string expected)
    {
        var component = new HaComponentConfig { ComponentType = componentType, ObjectId = "obj", DeviceClass = deviceClass };

        HaDeviceMapper.GetStateKey(component).Should().Be(expected);
    }

    [Fact]
    public void A_second_switch_channel_gets_its_own_state_key()
    {
        var component = new HaComponentConfig { ComponentType = "switch", ObjectId = "obj" };

        HaDeviceMapper.GetStateKey(component, 1).Should().Be("state_l2");
    }
}
