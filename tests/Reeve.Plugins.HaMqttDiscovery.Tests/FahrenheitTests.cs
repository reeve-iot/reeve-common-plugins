using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class FahrenheitTests
{
    private const string FahrenheitThermostat = """
        {"name":"Hall","uniq_id":"hall_tstat","temperature_unit":"F","min_temp":45,"max_temp":95,
         "current_temperature_topic":"hall/current","temperature_state_topic":"hall/target",
         "temperature_command_topic":"hall/target/set","dev":{"ids":"hall_tstat"}}
        """;

    [Fact]
    public async Task A_fahrenheit_thermostat_reports_celsius()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/climate/hall/config", FahrenheitThermostat, retained: false, default);

        await harness.Plugin.ProcessMessageAsync("hall/current", "68", retained: false, default);
        await harness.Plugin.ProcessMessageAsync("hall/target", "77", retained: false, default);

        var state = harness.LatestState("hall_tstat").Should().BeOfType<ClimateDevice>().Subject;
        state.CurrentTemperature.Should().BeApproximately(20, 0.001);
        state.TargetTemperature.Should().BeApproximately(25, 0.001);
    }

    [Fact]
    public async Task A_fahrenheit_thermostat_declares_its_range_in_celsius()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/climate/hall/config", FahrenheitThermostat, retained: false, default);

        var target = harness.Discovered.Last().Should().BeOfType<DiscoveredClimateDevice>().Which.TargetTemperature!;
        target.MinValue.Should().BeApproximately(7.2, 0.001);
        target.MaxValue.Should().BeApproximately(35, 0.001);
    }

    [Fact]
    public async Task A_celsius_setpoint_goes_to_a_fahrenheit_thermostat_in_fahrenheit_on_its_step()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/climate/hall/config", FahrenheitThermostat, retained: false, default);

        await harness.Plugin.SendDeviceCommandAsync(
            "hall_tstat", DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 21)), default);

        var published = harness.Published.Should().ContainSingle().Subject;
        published.Topic.Should().Be("hall/target/set");
        published.Payload.Should().Be("70", "21 °C is 69.8 °F, sent on the default whole-degree step");
    }

    [Fact]
    public async Task A_fahrenheit_temperature_sensor_reports_celsius()
    {
        var harness = await PluginHarness.StartAsync();
        await harness.Plugin.ProcessMessageAsync("homeassistant/sensor/porch/temperature/config",
            """{"name":"Porch","dev_cla":"temperature","unit_of_meas":"°F","stat_t":"porch/temperature","uniq_id":"porch_t","dev":{"ids":"porch"}}""",
            retained: false, default);

        await harness.Plugin.ProcessMessageAsync("porch/temperature", "77", retained: false, default);

        harness.LatestState("porch").Should().BeOfType<SensorDevice>().Which.Temperature.Should().BeApproximately(25, 0.001);
    }
}
