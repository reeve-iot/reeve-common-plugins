using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class SameClassReadingsTests
{
    private static string PhaseConfig(string phase) => $$$"""
        {"name":"Power {{{phase}}}","dev_cla":"power","unit_of_meas":"W","stat_t":"meter/{{{phase}}}/power",
         "uniq_id":"meter_power_{{{phase}}}","dev":{"ids":"meter"}}
        """;

    [Fact]
    public async Task Two_power_sensors_on_one_device_keep_their_own_readings()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/meter/l2/config", PhaseConfig("l2"), retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/meter/l1/config", PhaseConfig("l1"), retained: false, default);

        await harness.Plugin.ProcessMessageAsync("meter/l1/power", "100", retained: false, default);
        await harness.Plugin.ProcessMessageAsync("meter/l2/power", "250", retained: false, default);

        var state = harness.LatestState("meter").Should().BeOfType<SensorDevice>().Subject;
        state.Power.Should().Be(100, "the first phase by unique id is the device's power reading and the second does not overwrite it");
        state.UnmappedProperties.Should().ContainSingle(p => p.CurrentValue == "250", "the second power sensor is exposed under its own key");
    }

    [Fact]
    public async Task The_primary_reading_does_not_depend_on_the_order_the_configs_arrive_in()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/meter/l1/config", PhaseConfig("l1"), retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/meter/l2/config", PhaseConfig("l2"), retained: false, default);

        await harness.Plugin.ProcessMessageAsync("meter/l2/power", "250", retained: false, default);
        await harness.Plugin.ProcessMessageAsync("meter/l1/power", "100", retained: false, default);

        harness.LatestState("meter").Should().BeOfType<SensorDevice>().Which.Power.Should().Be(100);
    }

    [Fact]
    public async Task Removing_the_primary_reading_promotes_the_other_one()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/meter/l1/config", PhaseConfig("l1"), retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/meter/l2/config", PhaseConfig("l2"), retained: false, default);
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/meter/l1/config", "", retained: false, default);

        await harness.Plugin.ProcessMessageAsync("meter/l2/power", "250", retained: false, default);

        harness.LatestState("meter").Should().BeOfType<SensorDevice>().Which.Power.Should().Be(250);
    }

    [Theory]
    [InlineData("power", "power")]
    [InlineData("voltage", "voltage")]
    public void A_numeric_meter_keeps_its_key_over_a_binary_sensor_of_the_same_class(string deviceClass, string key)
    {
        var binary = HaComponentConfig.Parse("binary_sensor", "plug", "on", $$$"""{"dev_cla":"{{{deviceClass}}}","stat_t":"plug/on","uniq_id":"a_on","dev":{"ids":"plug"}}""")!;
        var meter = HaComponentConfig.Parse("sensor", "plug", "meter", $$$"""{"dev_cla":"{{{deviceClass}}}","stat_t":"plug/meter","uniq_id":"b_meter","dev":{"ids":"plug"}}""")!;

        var keys = HaDeviceMapper.ReadingStateKeys([binary, meter]);

        keys[meter].Should().Be(key, "the numeric reading is the one the typed feature reads");
        keys[binary].Should().NotBe(key);
    }

    [Fact]
    public void A_detector_keeps_its_key_over_a_level_sensor_of_the_same_class()
    {
        var detector = HaComponentConfig.Parse("binary_sensor", "alarm", "co", """{"dev_cla":"carbon_monoxide","stat_t":"alarm/co","uniq_id":"z_co","dev":{"ids":"alarm"}}""")!;
        var level = HaComponentConfig.Parse("sensor", "alarm", "ppm", """{"dev_cla":"carbon_monoxide","stat_t":"alarm/ppm","uniq_id":"a_ppm","dev":{"ids":"alarm"}}""")!;

        HaDeviceMapper.ReadingStateKeys([level, detector])[detector].Should().Be("carbon_monoxide");
    }
}
