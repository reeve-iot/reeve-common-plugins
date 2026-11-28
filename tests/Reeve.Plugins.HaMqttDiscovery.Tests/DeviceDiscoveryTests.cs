using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class DeviceDiscoveryTests
{
    private const string ConfigTopic = "homeassistant/device/climate_box/config";

    private const string BothReadings = """
        {"dev":{"ids":"climate_box","name":"Climate box"},"o":{"name":"fw"},"~":"box","stat_t":"~/state",
         "cmps":{
           "t":{"p":"sensor","dev_cla":"temperature","unit_of_meas":"°C","val_tpl":"{{ value_json.temperature }}","uniq_id":"box_t"},
           "h":{"p":"sensor","dev_cla":"humidity","unit_of_meas":"%","val_tpl":"{{ value_json.humidity }}","uniq_id":"box_h"}}}
        """;

    private const string TemperatureOnly = """
        {"dev":{"ids":"climate_box","name":"Climate box"},"o":{"name":"fw"},"~":"box","stat_t":"~/state",
         "cmps":{
           "t":{"p":"sensor","dev_cla":"temperature","unit_of_meas":"°C","val_tpl":"{{ value_json.temperature }}","uniq_id":"box_t"},
           "h":{"p":"sensor"}}}
        """;

    [Fact]
    public async Task Every_component_of_a_device_config_is_discovered_with_the_shared_options()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync(ConfigTopic, BothReadings, retained: false, default);

        await harness.Plugin.ProcessMessageAsync("box/state", """{"temperature":21.5,"humidity":40}""", retained: false, default);

        var state = harness.LatestState("climate_box").Should().BeOfType<SensorDevice>().Subject;
        state.Temperature.Should().Be(21.5);
        state.Humidity.Should().Be(40);
    }

    [Fact]
    public async Task A_component_left_with_only_its_platform_is_removed()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync(ConfigTopic, BothReadings, retained: false, default);

        await harness.Plugin.ProcessMessageAsync(ConfigTopic, TemperatureOnly, retained: false, default);

        var sensor = harness.Discovered.Last().Should().BeOfType<DiscoveredSensorDevice>().Subject;
        sensor.Temperature.Should().NotBeNull();
        sensor.Humidity.Should().BeNull("the humidity component was removed from the device config");
    }

    [Fact]
    public async Task A_component_missing_from_an_updated_config_is_removed()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync(ConfigTopic, BothReadings, retained: false, default);

        await harness.Plugin.ProcessMessageAsync(ConfigTopic, TemperatureOnly.Replace(""","h":{"p":"sensor"}""", "", StringComparison.Ordinal), retained: false, default);

        harness.Discovered.Last().Should().BeOfType<DiscoveredSensorDevice>().Which.Humidity.Should().BeNull();
    }

    [Fact]
    public async Task An_empty_device_config_removes_every_component()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync(ConfigTopic, BothReadings, retained: false, default);
        await harness.Plugin.ProcessMessageAsync("box/state", """{"temperature":21.5,"humidity":40}""", retained: false, default);

        await harness.Plugin.ProcessMessageAsync(ConfigTopic, string.Empty, retained: false, default);
        await harness.Plugin.ProcessMessageAsync("box/state", """{"temperature":30,"humidity":90}""", retained: false, default);

        harness.LatestState("climate_box").Should().BeOfType<SensorDevice>().Which.Temperature.Should().Be(21.5,
            "the device is gone, so its state topic is no longer read");
    }

    [Fact]
    public async Task A_device_config_whose_component_names_no_platform_is_refused()
    {
        var harness = await PluginHarness.StartAsync();

        await harness.Plugin.ProcessMessageAsync(ConfigTopic,
            """{"dev":{"ids":"climate_box"},"cmps":{"t":{"dev_cla":"temperature","stat_t":"box/t","uniq_id":"box_t"}}}""",
            retained: false, default);

        harness.Discovered.Should().BeEmpty();
        harness.Warnings.Should().ContainSingle(w => w.Contains("device discovery config", StringComparison.Ordinal));
    }
}
