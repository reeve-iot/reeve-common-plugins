using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Meross.Tests;

public sealed class LightTests
{
    [Fact]
    public async Task A_colour_bulb_declares_what_its_ability_list_offers()
    {
        await using var rig = await Rig.StartedAsync("msl320cpr");

        var described = rig.Described<DiscoveredLightDevice>();
        described.Brightness.Should().NotBeNull();
        described.Color.Should().NotBeNull();
        described.ColorTemperature!.MinValue.Should().Be(2700);
        described.ColorTemperature.MaxValue.Should().Be(6500);

        var state = rig.State<LightDevice>();
        state.IsOn.Should().BeFalse();
        state.Brightness.Should().Be(100);
        state.Color.Should().Be(new ColorValue(0, 255, 214));
        state.ColorTemperature.Should().BeNull();
    }

    [Fact]
    public async Task Turning_a_bulb_on_uses_its_toggle()
    {
        await using var rig = await Rig.StartedAsync("msl320cpr");

        await rig.SendAsync(DeviceCommandValue.Toggle("light.isOn", true), DeviceType.Light);

        rig.Device.Sets.Should().ContainSingle().Which.Namespace.Should().Be("Appliance.Control.ToggleX");
        rig.State<LightDevice>().IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task A_colour_temperature_moves_the_bulb_to_white_mode_and_keeps_its_brightness()
    {
        await using var rig = await Rig.StartedAsync("msl320cpr");

        await rig.SendAsync(DeviceCommandValue.Number("light.colorTemperature", 6500), DeviceType.Light);

        var light = rig.Device.Sets.Single().Payload["light"]!;
        light["capacity"]!.GetValue<int>().Should().Be(6);
        light["temperature"]!.GetValue<int>().Should().Be(100);
        light["luminance"]!.GetValue<int>().Should().Be(100);
        var state = rig.State<LightDevice>();
        state.ColorTemperature.Should().Be(6500);
        state.Color.Should().BeNull();
    }

    [Fact]
    public async Task A_colour_moves_the_bulb_to_colour_mode()
    {
        await using var rig = await Rig.StartedAsync("msl450");

        await rig.SendAsync(DeviceCommandValue.Color("light.color", new ColorValue(255, 16, 0)), DeviceType.Light);

        var light = rig.Device.Sets.Single().Payload["light"]!;
        light["capacity"]!.GetValue<int>().Should().Be(5);
        light["rgb"]!.GetValue<int>().Should().Be(0xFF1000);
        rig.State<LightDevice>().Color.Should().Be(new ColorValue(255, 16, 0));
    }

    [Fact]
    public async Task A_brightness_restates_the_colour_the_bulb_shows()
    {
        await using var rig = await Rig.StartedAsync("msl450");

        await rig.SendAsync(DeviceCommandValue.Number("light.brightness", 40), DeviceType.Light);

        var light = rig.Device.Sets.Single().Payload["light"]!;
        light["capacity"]!.GetValue<int>().Should().Be(4);
        light["luminance"]!.GetValue<int>().Should().Be(40);
        light["rgb"]!.GetValue<int>().Should().Be(62719);
        rig.State<LightDevice>().Brightness.Should().Be(40);
        rig.State<LightDevice>().Color.Should().Be(new ColorValue(0, 244, 255));
    }

    [Theory]
    [InlineData(1, 2700)]
    [InlineData(100, 6500)]
    public async Task The_colour_temperature_range_maps_onto_kelvin(int native, int kelvin)
    {
        var rig = new Rig("msl320cpr");
        await using var _ = rig;
        rig.Device.Change((state, _) =>
        {
            state["light"]!["capacity"] = 6;
            state["light"]!["temperature"] = native;
        });

        await rig.StartAsync();

        rig.State<LightDevice>().ColorTemperature.Should().Be(kelvin);
    }

    [Fact]
    public async Task A_light_whose_switch_is_not_among_the_toggles_is_switched_by_its_light_message()
    {
        var rig = new Rig("msl320cpr");
        await using var _ = rig;
        rig.Device.Change((state, _) =>
        {
            state.Remove("togglex");
            state["light"]!["onoff"] = 0;
        });

        await rig.StartAsync();
        rig.State<LightDevice>().IsOn.Should().BeFalse();

        await rig.SendAsync(DeviceCommandValue.Toggle("light.isOn", true), DeviceType.Light);

        rig.Device.Sets.Should().ContainSingle().Which.Namespace.Should().Be("Appliance.Control.Light");
        rig.State<LightDevice>().IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task A_light_that_does_not_name_its_capabilities_is_a_dimmer()
    {
        var rig = new Rig("msl320cpr");
        await using var _ = rig;
        rig.Device.ChangeAbility(ability => ability["Appliance.Control.Light"] = new System.Text.Json.Nodes.JsonObject());

        await rig.StartAsync();

        var described = rig.Described<DiscoveredLightDevice>();
        described.Brightness.Should().NotBeNull();
        described.Color.Should().BeNull();
        described.ColorTemperature.Should().BeNull();
    }

    [Fact]
    public async Task A_brightness_sent_with_a_colour_keeps_the_colour_mode()
    {
        await using var rig = await Rig.StartedAsync("msl450");

        await rig.Plugin.SendDeviceCommandAsync(
            Rig.Root,
            new DeviceCommand(DeviceType.Light,
            [
                DeviceCommandValue.Color("light.color", new ColorValue(255, 16, 0)),
                DeviceCommandValue.Number("light.brightness", 40),
            ]),
            CancellationToken.None);

        rig.Device.Sets.Single().Payload["light"]!["capacity"]!.GetValue<int>().Should().Be(5);
        rig.State<LightDevice>().Brightness.Should().Be(40);
        rig.State<LightDevice>().Color.Should().Be(new ColorValue(255, 16, 0));
    }
}
