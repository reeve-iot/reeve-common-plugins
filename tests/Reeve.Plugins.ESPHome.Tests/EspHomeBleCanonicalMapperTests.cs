using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class EspHomeBleCanonicalMapperTests
{
    [Fact]
    public void ToDiscoveredDevice_MapsCapabilityTokensToSensorSlots_WithDecoderStateKeys()
    {
        var device = EspHomeBleCanonicalMapper.ToDiscoveredDevice(
            "node-1/ble/A4:C1:38:00:00:01", "node-1", "LYWSD03MMC",
            new[] { "Temperature", "Humidity", "Battery" });

        var sensor = device.Should().BeOfType<DiscoveredSensorDevice>().Subject;
        sensor.SourceId.Should().Be("node-1/ble/A4:C1:38:00:00:01");
        sensor.FriendlyName.Should().Be("LYWSD03MMC");
        sensor.Temperature!.StateKey.Should().Be("temperature");
        sensor.Humidity!.StateKey.Should().Be("humidity");
        sensor.BatteryLevel!.StateKey.Should().Be("battery");
    }

    [Fact]
    public void ToDiscoveredDevice_OmitsSlotsForAbsentCapabilities()
    {
        var device = (DiscoveredSensorDevice)EspHomeBleCanonicalMapper.ToDiscoveredDevice(
            "node-1/ble/AA:BB:CC:DD:EE:FF", "node-1", "sensor", new[] { "Temperature" });

        device.Temperature.Should().NotBeNull();
        device.Humidity.Should().BeNull();
        device.BatteryLevel.Should().BeNull();
    }

    [Fact]
    public void ToRawStateJson_SerializesTelemetryByTheDeclaredStateKeys()
    {
        var telemetry = new Dictionary<string, object> { ["temperature"] = 25.0, ["humidity"] = 46.7, ["battery"] = 100 };

        var json = EspHomeBleCanonicalMapper.ToRawStateJson(telemetry);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        doc.RootElement.GetProperty("temperature").GetDouble().Should().Be(25.0);
        doc.RootElement.GetProperty("humidity").GetDouble().Should().Be(46.7);
        doc.RootElement.GetProperty("battery").GetInt32().Should().Be(100);
    }
}
