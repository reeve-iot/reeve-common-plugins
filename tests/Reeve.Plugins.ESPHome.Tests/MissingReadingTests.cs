using AwesomeAssertions;
using Xunit;
using System.Text.Json;
using Google.Protobuf;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.ESPHome;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class MissingReadingTests
{
    private const string Node = "a0b765000001";

    private static CanonicalDevice? Canonical(IMessage entity, IMessage state)
    {
        var discovered = EspHomeDiscoveryMapper.MapEntityToDevice(entity, Node)!;
        var json = JsonSerializer.Serialize(EspHomeStateValues.From(entity, state), ESPHomeJson.Default.Object);
        return EspHomeStateParser.Parse(discovered, Guid.Empty, discovered.SourceId, "node", json, online: true, lastUpdateUtc: null);
    }

    private static readonly ListEntitiesSensorResponse Temperature = new()
    {
        Key = 1, ObjectId = "dht_temperature", Name = "Temperature", DeviceClass = "temperature", UnitOfMeasurement = "°C",
    };

    [Theory]
    [InlineData(float.NaN, false)]
    [InlineData(float.PositiveInfinity, false)]
    [InlineData(0f, true)]
    public void A_sensor_without_a_reading_reports_no_value(float reading, bool missingState)
    {
        var sensor = Canonical(Temperature, new SensorStateResponse { Key = 1, State = reading, MissingState = missingState })
            .Should().BeOfType<SensorDevice>().Subject;

        sensor.Temperature.Should().BeNull();
    }

    [Fact]
    public void A_sensor_reading_is_reported()
    {
        var sensor = Canonical(Temperature, new SensorStateResponse { Key = 1, State = 21.5f })
            .Should().BeOfType<SensorDevice>().Subject;

        sensor.Temperature.Should().Be(21.5);
    }

    [Fact]
    public void A_thermostat_without_a_current_temperature_reports_its_target_only()
    {
        var entity = new ListEntitiesClimateResponse
        {
            Key = 2, ObjectId = "heater", Name = "Heater", SupportedModes = { ClimateMode.Off, ClimateMode.Heat },
            VisualMinTemperature = 5, VisualMaxTemperature = 30,
        };

        var climate = Canonical(entity, new ClimateStateResponse
        {
            Key = 2, Mode = ClimateMode.Heat, CurrentTemperature = float.NaN, TargetTemperature = 20f,
            TargetTemperatureLow = float.NaN, TargetTemperatureHigh = float.NaN,
        }).Should().BeOfType<ClimateDevice>().Subject;

        climate.CurrentTemperature.Should().BeNull();
        climate.TargetTemperature.Should().Be(20);
    }

    [Fact]
    public void Light_and_cover_floats_that_are_not_numbers_are_reported_as_no_value()
    {
        var light = new ListEntitiesLightResponse { Key = 3, ObjectId = "lamp", SupportedColorModes = { ColorMode.Rgb } };
        var cover = new ListEntitiesCoverResponse { Key = 4, ObjectId = "blind", SupportsPosition = true };

        var lightState = () => JsonSerializer.Serialize(EspHomeStateValues.From(light, new LightStateResponse
        {
            Key = 3, State = true, Brightness = float.NaN, Red = float.NaN, Green = float.NaN, Blue = float.NaN,
            ColorTemperature = float.NaN,
        }), ESPHomeJson.Default.Object);
        var coverState = Canonical(cover, new CoverStateResponse { Key = 4, Position = float.NaN })
            .Should().BeOfType<CoverDevice>().Subject;

        lightState.Should().NotThrow();
        coverState.Position.Should().BeNull();
    }
}
