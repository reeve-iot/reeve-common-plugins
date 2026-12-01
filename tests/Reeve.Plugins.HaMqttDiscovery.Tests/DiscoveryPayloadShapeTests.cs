using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HaMqttDiscovery.Mqtt;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class DiscoveryPayloadShapeTests
{
    private const string EspHomeTemperatureConfig = """
        {"dev_cla":"temperature","unit_of_meas":"°C","stat_cla":"measurement","name":"Temperature",
         "stat_t":"livingroom/sensor/temperature/state","avty_t":"livingroom/status","uniq_id":"ESPsensortemperature",
         "dev":{"ids":"a0b765000001","name":"livingroom","sw":"2025.10.0 (ESPHome 2025.10.0)","mdl":"esp32dev",
                "mf":"Espressif","cns":[["mac","a0b765000001"]]}}
        """;

    private const string EspHomeHumidityConfig = """
        {"dev_cla":"humidity","unit_of_meas":"%","stat_cla":"measurement","name":"Humidity",
         "stat_t":"livingroom/sensor/humidity/state","avty_t":"livingroom/status","uniq_id":"ESPsensorhumidity",
         "dev":{"ids":"a0b765000001","name":"livingroom","mdl":"esp32dev","mf":"Espressif"}}
        """;

    private const string KitchenJsonLightConfig = """
        {"~":"homeassistant/light/kitchen","name":"Kitchen","uniq_id":"kitchen_light",
         "cmd_t":"~/set","stat_t":"~/state","schema":"json","brightness":true,"sup_clrm":["rgb"]}
        """;

    private static string SharedTopicSensor(string key, string deviceClass, string unit) => $$$"""
        {"name":"{{{key}}}","device_class":"{{{deviceClass}}}","unit_of_measurement":"{{{unit}}}","state_class":"measurement",
         "state_topic":"zigbee2mqtt/bedroom_climate","value_template":"{{ value_json.{{{key}}} }}",
         "unique_id":"0x00158d0001_{{{key}}}_zigbee2mqtt",
         "availability":[{"topic":"zigbee2mqtt/bridge/state","value_template":"{{ value_json.state }}"}],
         "device":{"identifiers":["zigbee2mqtt_0x00158d0001"],"name":"bedroom_climate","model":"Aqara temperature sensor","manufacturer":"Aqara"}}
        """;

    [Fact]
    public async Task Abbreviated_esphome_configs_form_one_device_that_reads_its_state_topics()
    {
        var harness = await PluginHarness.StartAsync();

        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/livingroom/temperature/config", EspHomeTemperatureConfig, retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/livingroom/humidity/config", EspHomeHumidityConfig, retained: false, default);
        await harness.Plugin.ProcessMessageAsync("livingroom/sensor/temperature/state", "21.5", retained: false, default);
        await harness.Plugin.ProcessMessageAsync("livingroom/sensor/humidity/state", "48.2", retained: false, default);

        harness.Discovered.Select(d => d.SourceId).Distinct().Should().Equal("a0b765000001");
        var sensor = harness.LatestState("a0b765000001").Should().BeOfType<SensorDevice>().Subject;
        sensor.Temperature.Should().Be(21.5);
        sensor.Humidity.Should().Be(48.2);
    }

    [Fact]
    public async Task Every_component_on_a_shared_json_state_topic_reads_its_own_value_template()
    {
        var harness = await PluginHarness.StartAsync();

        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/0x00158d0001/temperature/config", SharedTopicSensor("temperature", "temperature", "°C"), retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/0x00158d0001/humidity/config", SharedTopicSensor("humidity", "humidity", "%"), retained: false, default);
        await harness.Plugin.ProcessMessageAsync("zigbee2mqtt/bedroom_climate", """{"temperature":21.5,"humidity":48.2,"battery":97,"linkquality":120}""", retained: false, default);

        var sensor = harness.LatestState("zigbee2mqtt_0x00158d0001").Should().BeOfType<SensorDevice>().Subject;
        sensor.Temperature.Should().Be(21.5);
        sensor.Humidity.Should().Be(48.2);
    }

    [Fact]
    public async Task A_component_whose_value_template_cannot_be_evaluated_gets_no_state_and_its_siblings_still_do()
    {
        var harness = await PluginHarness.StartAsync();
        var unsupported = SharedTopicSensor("humidity", "humidity", "%")
            .Replace("{{ value_json.humidity }}", "{{ (value_json.humidity * 10) | round(1) }}", StringComparison.Ordinal);

        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/0x00158d0001/temperature/config", SharedTopicSensor("temperature", "temperature", "°C"), retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/0x00158d0001/humidity/config", unsupported, retained: false, default);
        await harness.Plugin.ProcessMessageAsync("zigbee2mqtt/bedroom_climate", """{"temperature":21.5,"humidity":48.2}""", retained: false, default);

        var sensor = harness.LatestState("zigbee2mqtt_0x00158d0001").Should().BeOfType<SensorDevice>().Subject;
        sensor.Temperature.Should().Be(21.5);
        sensor.Humidity.Should().BeNull();
    }

    [Fact]
    public async Task Json_schema_light_with_topic_base_reports_brightness_and_colour()
    {
        var harness = await PluginHarness.StartAsync();

        await harness.Plugin.ProcessMessageAsync("homeassistant/light/kitchen/config", KitchenJsonLightConfig, retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/kitchen/state",
            """{"state":"ON","brightness":128,"color_mode":"rgb","color":{"r":255,"g":0,"b":0}}""", retained: false, default);

        var light = harness.LatestState("kitchen_light").Should().BeOfType<LightDevice>().Subject;
        light.IsOn.Should().BeTrue();
        light.Brightness.Should().Be(50);
        light.Color.Should().NotBeNull();
        (light.Color!.Red, light.Color.Green, light.Color.Blue).Should().Be(((byte)255, (byte)0, (byte)0));
    }

    [Fact]
    public async Task Json_schema_light_takes_brightness_and_colour_commands_as_one_json_message()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/kitchen/config", KitchenJsonLightConfig, retained: false, default);

        await harness.Plugin.SendDeviceCommandAsync("kitchen_light", new DeviceCommand(DeviceType.Light,
        [
            DeviceCommandValue.Toggle("light.isOn", true),
            DeviceCommandValue.Number("light.brightness", 100),
            DeviceCommandValue.Color("light.color", new ColorValue(0, 0, 255)),
        ]), default);

        var published = harness.Published.Should().ContainSingle().Subject;
        published.Topic.Should().Be("homeassistant/light/kitchen/set");
        using var payload = JsonDocument.Parse(published.Payload);
        payload.RootElement.GetProperty("state").GetString().Should().Be("ON");
        payload.RootElement.GetProperty("brightness").GetInt32().Should().Be(255);
        var color = payload.RootElement.GetProperty("color");
        (color.GetProperty("r").GetInt32(), color.GetProperty("g").GetInt32(), color.GetProperty("b").GetInt32()).Should().Be((0, 0, 255));
    }

    private const string Z2mDoorContactConfig = """
        {"name":"Contact","device_class":"door","payload_on":false,"payload_off":true,
         "state_topic":"zigbee2mqtt/front_door","value_template":"{{ value_json.contact }}",
         "unique_id":"0x00158d0002_contact_zigbee2mqtt",
         "availability":[{"topic":"zigbee2mqtt/bridge/state","value_template":"{{ value_json.state }}"}],
         "device":{"identifiers":["zigbee2mqtt_0x00158d0002"],"name":"front_door","model":"MCCGQ11LM","manufacturer":"Aqara"}}
        """;

    [Theory]
    [InlineData("""{"state":"online"}""", true)]
    [InlineData("""{"state":"offline"}""", false)]
    public async Task Zigbee2mqtt_bridge_state_json_drives_availability_through_its_value_template(string bridgeState, bool online)
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/0x00158d0001/temperature/config", SharedTopicSensor("temperature", "temperature", "°C"), retained: false, default);

        await harness.Plugin.ProcessMessageAsync("zigbee2mqtt/bridge/state", bridgeState, retained: true, default);

        harness.Availability.Should().Equal(("zigbee2mqtt_0x00158d0001", online));
    }

    [Theory]
    [InlineData("connected", true)]
    [InlineData("lost", false)]
    public async Task A_single_availability_object_with_its_own_payloads_drives_availability(string payload, bool online)
    {
        var harness = await PluginHarness.StartAsync();
        var config = SharedTopicSensor("temperature", "temperature", "°C").Replace(
            """[{"topic":"zigbee2mqtt/bridge/state","value_template":"{{ value_json.state }}"}]""",
            """{"topic":"plug/availability","payload_available":"connected","payload_not_available":"lost"}""", StringComparison.Ordinal);
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/0x00158d0001/temperature/config", config, retained: false, default);

        await harness.Plugin.ProcessMessageAsync("plug/availability", payload, retained: true, default);

        harness.Availability.Should().Equal(("zigbee2mqtt_0x00158d0001", online));
    }

    [Theory]
    [InlineData("""{"contact":false}""", true)]
    [InlineData("""{"contact":true}""", false)]
    public async Task A_zigbee2mqtt_door_sensor_compares_its_reading_with_boolean_payload_on_and_off(string reading, bool open)
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/binary_sensor/0x00158d0002/contact/config", Z2mDoorContactConfig, retained: false, default);

        await harness.Plugin.ProcessMessageAsync("zigbee2mqtt/front_door", reading, retained: false, default);

        harness.LatestState("zigbee2mqtt_0x00158d0002").Should().BeOfType<SensorDevice>().Which.ContactOpen.Should().Be(open);
    }

    [Theory]
    [InlineData("ON", true)]
    [InlineData("OFF", false)]
    public async Task A_binary_sensor_without_payloads_uses_on_and_off(string reading, bool detected)
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/binary_sensor/hall/motion/config",
            """{"name":"Motion","dev_cla":"motion","stat_t":"hall/binary_sensor/motion/state","uniq_id":"ESPbinary_sensormotion","dev":{"ids":"a0b765000002","name":"hall"}}""",
            retained: false, default);

        await harness.Plugin.ProcessMessageAsync("hall/binary_sensor/motion/state", reading, retained: false, default);

        harness.LatestState("a0b765000002").Should().BeOfType<SensorDevice>().Which.MotionDetected.Should().Be(detected);
    }

    [Fact]
    public async Task A_raw_command_sends_light_keys_to_the_json_light_and_other_keys_to_their_own_topics()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/kitchen/config", KitchenJsonLightConfig, retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/number/kitchen/level/config",
            """{"name":"Level","uniq_id":"kitchen_level","cmd_t":"kitchen/level/set","stat_t":"kitchen/level","min":0,"max":10,"dev":{"ids":"kitchen_light"}}""",
            retained: false, default);

        await harness.Plugin.SendDeviceCommandAsync("kitchen_light", "raw", """{"brightness":200,"level":2}""", default);

        var published = harness.Published.ToDictionary(m => m.Topic, m => m.Payload);
        published.Should().HaveCount(2);
        published["homeassistant/light/kitchen/set"].Should().Be("""{"brightness":200}""");
        published.Should().ContainKey("kitchen/level/set");
    }

    [Fact]
    public async Task A_raw_command_keeps_transition_flash_and_white_on_the_json_light()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/light/kitchen/config", KitchenJsonLightConfig, retained: false, default);

        await harness.Plugin.SendDeviceCommandAsync("kitchen_light", "raw", """{"state":"ON","transition":2,"flash":"short","white":128}""", default);

        var published = harness.Published.Should().ContainSingle().Subject;
        published.Topic.Should().Be("homeassistant/light/kitchen/set");
        using var payload = JsonDocument.Parse(published.Payload);
        payload.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("state", "transition", "flash", "white");
    }

    [Fact]
    public async Task A_thermostat_reads_its_state_topics_through_its_generic_value_template()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/climate/hall/config",
            """{"name":"Hall","uniq_id":"hall_trv","current_temperature_topic":"hall/trv","value_template":"{{ value_json.local_temperature }}","mode_state_topic":"hall/trv","mode_state_template":"{{ value_json.system_mode }}","modes":["off","heat"],"dev":{"ids":"hall_trv"}}""",
            retained: false, default);

        await harness.Plugin.ProcessMessageAsync("hall/trv", """{"local_temperature":19.5,"system_mode":"heat"}""", retained: false, default);

        harness.LatestState("hall_trv").Should().BeOfType<ClimateDevice>().Which.CurrentTemperature.Should().Be(19.5);
    }
}
