using System.Text.Json;
using AwesomeAssertions;
using Google.Protobuf;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class UnitNormalisationTests
{
    private const string Node = "a0b765000001";

    private static CanonicalDevice? Canonical(IMessage entity, IMessage state)
    {
        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, Node)!;
        var json = JsonSerializer.Serialize(ESPHomeStateValues.From(entity, state), ESPHomeJson.Default.Object);
        return ESPHomeStateParser.Parse(discovered, Guid.Empty, discovered.SourceId, "node", json, online: true, lastUpdateUtc: null);
    }

    private static ListEntitiesSensorResponse Sensor(string deviceClass, string unit) =>
        new() { Key = 7, ObjectId = "reading", Name = "Reading", DeviceClass = deviceClass, UnitOfMeasurement = unit };

    [Theory]
    [InlineData("°F", 71.6f, 22.0)]
    [InlineData("K", 295.15f, 22.0)]
    [InlineData("°C", 22f, 22.0)]
    public void A_temperature_sensor_is_stored_in_celsius_whatever_unit_the_node_declares(string unit, float reading, double celsius)
    {
        var sensor = Canonical(Sensor("temperature", unit), new SensorStateResponse { Key = 7, State = reading })
            .Should().BeOfType<SensorDevice>().Subject;

        sensor.Temperature.Should().BeApproximately(celsius, 0.001);
    }

    [Theory]
    [InlineData("kW", 1.5f, 1500.0)]
    [InlineData("mW", 250f, 0.25)]
    [InlineData("W", 60f, 60.0)]
    public void A_power_sensor_is_stored_in_watts_whatever_unit_the_node_declares(string unit, float reading, double watts)
    {
        var sensor = Canonical(Sensor("power", unit), new SensorStateResponse { Key = 7, State = reading })
            .Should().BeOfType<SensorDevice>().Subject;

        sensor.Power.Should().BeApproximately(watts, 0.001);
    }

    private static ListEntitiesClimateResponse FahrenheitThermostat(bool twoPoint) => new()
    {
        Key = 41, ObjectId = "thermostat", Name = "Thermostat", SupportsCurrentTemperature = true,
        SupportsTwoPointTargetTemperature = twoPoint, TemperatureUnit = TemperatureUnit.Fahrenheit,
        SupportedModes = { ClimateMode.Off, ClimateMode.Heat, ClimateMode.Cool },
        VisualMinTemperature = 50, VisualMaxTemperature = 95, VisualTargetTemperatureStep = 1,
    };

    [Fact]
    public void A_fahrenheit_thermostat_reports_its_readings_in_celsius()
    {
        var climate = Canonical(FahrenheitThermostat(twoPoint: false), new ClimateStateResponse
        {
            Key = 41, Mode = ClimateMode.Heat, CurrentTemperature = 68f, TargetTemperature = 71.6f,
        }).Should().BeOfType<ClimateDevice>().Subject;

        climate.CurrentTemperature.Should().BeApproximately(20.0, 0.001);
        climate.TargetTemperature.Should().BeApproximately(22.0, 0.001);
    }

    [Fact]
    public void A_fahrenheit_two_point_thermostat_reports_setpoints_and_bounds_in_celsius()
    {
        var climate = Canonical(FahrenheitThermostat(twoPoint: true), new ClimateStateResponse
        {
            Key = 41, Mode = ClimateMode.Heat, CurrentTemperature = 68f, TargetTemperatureLow = 64.4f, TargetTemperatureHigh = 77f,
        }).Should().BeOfType<ClimateDevice>().Subject;
        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(FahrenheitThermostat(twoPoint: true), Node)
            .Should().BeOfType<DiscoveredClimateDevice>().Subject;

        climate.HeatingSetpoint.Should().BeApproximately(18.0, 0.001);
        climate.CoolingSetpoint.Should().BeApproximately(25.0, 0.001);
        discovered.HeatingSetpoint!.MinValue.Should().BeApproximately(10.0, 0.001);
        discovered.HeatingSetpoint.MaxValue.Should().BeApproximately(35.0, 0.001);
        discovered.HeatingSetpoint.Step.Should().BeApproximately(5.0 / 9.0, 0.0001);
    }

    [Fact]
    public void A_setpoint_command_to_a_fahrenheit_thermostat_is_sent_in_fahrenheit()
    {
        var single = ESPHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 21)),
            FahrenheitThermostat(twoPoint: false)).Should().BeOfType<ClimateCommandRequest>().Subject;
        var pair = ESPHomeCommandTranslator.Translate(new DeviceCommand(DeviceType.Climate,
            [
                DeviceCommandValue.Number("climate.heatingSetpoint", 18),
                DeviceCommandValue.Number("climate.coolingSetpoint", 25),
            ]), FahrenheitThermostat(twoPoint: true)).Should().BeOfType<ClimateCommandRequest>().Subject;

        single.TargetTemperature.Should().BeApproximately(69.8f, 0.001f);
        pair.TargetTemperatureLow.Should().BeApproximately(64.4f, 0.001f);
        pair.TargetTemperatureHigh.Should().BeApproximately(77f, 0.001f);
    }

    [Fact]
    public void A_celsius_thermostat_is_sent_its_setpoint_unchanged()
    {
        var celsius = FahrenheitThermostat(twoPoint: false);
        celsius.TemperatureUnit = TemperatureUnit.Celsius;

        var request = ESPHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 21.5)), celsius)
            .Should().BeOfType<ClimateCommandRequest>().Subject;

        request.TargetTemperature.Should().Be(21.5f);
    }
}
