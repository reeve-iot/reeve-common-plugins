using AwesomeAssertions;
using Xunit;
using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Zigbee2Mqtt;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class ColorLightTests
{
    private const string HueColorBulb = """
        {"ieee_address":"0x0017880106f1a2b3","friendly_name":"living_room_bulb","type":"Router",
         "definition":{"model":"9290012573A","vendor":"Philips","exposes":[
           {"type":"light","features":[
             {"type":"binary","name":"state","label":"State","property":"state","access":7,"value_on":"ON","value_off":"OFF","value_toggle":"TOGGLE"},
             {"type":"numeric","name":"brightness","label":"Brightness","property":"brightness","access":7,"value_min":0,"value_max":254},
             {"type":"numeric","name":"color_temp","label":"Color temp","property":"color_temp","access":7,"unit":"mired","value_min":153,"value_max":500},
             {"type":"composite","name":"color_xy","label":"Color (X/Y)","property":"color","access":7,"features":[
               {"type":"numeric","name":"x","label":"X","property":"x","access":7},
               {"type":"numeric","name":"y","label":"Y","property":"y","access":7}]},
             {"type":"composite","name":"color_hs","label":"Color (HS)","property":"color","access":7,"features":[
               {"type":"numeric","name":"hue","label":"Hue","property":"hue","access":7},
               {"type":"numeric","name":"saturation","label":"Saturation","property":"saturation","access":7}]}]},
           {"type":"enum","name":"effect","label":"Effect","property":"effect","access":2,"values":["blink","breathe","okay","channel_change","finish_effect","stop_effect"]},
           {"type":"numeric","name":"linkquality","label":"Linkquality","property":"linkquality","access":1,"unit":"lqi","value_min":0,"value_max":255}]}}
        """;

    private static DiscoveredLightDevice Bulb()
    {
        using var doc = JsonDocument.Parse(HueColorBulb);
        return Zigbee2MqttPlugin.ParseTypedDiscoveredDevice(doc.RootElement).Should().BeOfType<DiscoveredLightDevice>().Subject;
    }

    [Fact]
    public void A_colour_bulb_exposing_color_xy_and_color_hs_gets_a_controllable_colour_feature()
    {
        var light = Bulb();

        light.Color.Should().NotBeNull();
        light.Color!.IsControllable.Should().BeTrue();
        (light.UnmappedProperties?.Count ?? 0).Should().BeLessThanOrEqualTo(1, "only linkquality is left unmapped once colour is consumed");
    }

    [Fact]
    public void An_xy_colour_state_is_reported_as_rgb_with_its_xy_coordinates()
    {
        var state = Zigbee2MqttStateParser.Parse(Bulb(), Guid.Empty, "0x0017880106f1a2b3", "living_room_bulb",
            """{"state":"ON","brightness":254,"color_mode":"xy","color":{"x":0.64,"y":0.33,"hue":0,"saturation":100},"linkquality":120}""",
            online: true, lastUpdateUtc: null);

        var color = state.Should().BeOfType<LightDevice>().Subject.Color;
        color.Should().NotBeNull();
        (color!.Red, color.Green, color.Blue).Should().Be(((byte)255, (byte)0, (byte)0));
        color.Model.Should().Be(ColorModel.Xy);
        (color.X, color.Y).Should().Be((0.64, 0.33));
    }

    [Fact]
    public void A_hue_saturation_colour_state_is_reported_as_rgb_with_hue_and_saturation()
    {
        var state = Zigbee2MqttStateParser.Parse(Bulb(), Guid.Empty, "0x0017880106f1a2b3", "living_room_bulb",
            """{"state":"ON","color_mode":"hs","color":{"hue":240,"saturation":100,"x":0.1355,"y":0.0399}}""",
            online: true, lastUpdateUtc: null);

        var color = state.Should().BeOfType<LightDevice>().Subject.Color;
        color.Should().NotBeNull();
        (color!.Red, color.Green, color.Blue).Should().Be(((byte)0, (byte)0, (byte)255));
        color.Model.Should().Be(ColorModel.HueSaturation);
        (color.Hue, color.Saturation).Should().Be((240.0, 100.0));
    }

    [Fact]
    public void A_colour_command_is_sent_as_the_color_object_zigbee2mqtt_accepts()
    {
        var wire = Zigbee2MqttCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Color("light.color", new ColorValue(46, 102, 150))), Bulb());

        wire.Keys.Should().Equal("color");
        JsonSerializer.Serialize(wire["color"]).Should().Be("""{"r":46,"g":102,"b":150}""");
    }

    [Fact]
    public void The_brightness_range_comes_from_value_min_and_value_max()
    {
        var light = Bulb();

        light.Brightness.Should().NotBeNull();
        light.Brightness!.MaxValue.Should().Be(100);
        light.ColorTemperature!.MinValue.Should().Be(2000);
        light.ColorTemperature.MaxValue.Should().Be(6536);
    }
}
