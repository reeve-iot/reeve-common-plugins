using AwesomeAssertions;
using Reeve.Ble.Decoding;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class BleSensorTableTests
{
    private static DeviceData Frame(params (string Key, object Value, string Capability)[] readings) => new(
        "Xiaomi", null, null,
        readings.ToDictionary(r => r.Key, r => r.Value),
        readings.Select(r => r.Capability).ToArray());

    private static readonly DeviceData Empty = Frame();
    private static readonly DeviceData Temperature = Frame(("temperature", 21.5, "Temperature"));
    private static readonly DeviceData Humidity = Frame(("humidity", 40.0, "Humidity"));

    [Fact]
    public void FrameWithoutCapability_FromUnknownAddress_CreatesNothing()
    {
        var table = new BleSensorTable();

        table.Merge("40:00:00:00:00:01", Empty).Should().BeNull();

        table.Count.Should().Be(0);
    }

    [Fact]
    public void FrameWithoutCapability_FromTrackedSensor_KeepsItsMergedReadings()
    {
        var table = new BleSensorTable();
        table.Merge("A4:C1:38:00:00:01", Temperature);

        var result = table.Merge("A4:C1:38:00:00:01", Empty);

        result.Should().NotBeNull();
        result!.Value.IsNew.Should().BeFalse();
        result.Value.Merged.Telemetry.Should().ContainKey("temperature");
    }

    [Fact]
    public void RotatingFrames_MergeIntoOneSensor_AnnouncedOnce()
    {
        var table = new BleSensorTable();

        table.Merge("A4:C1:38:00:00:01", Temperature)!.Value.IsNew.Should().BeTrue();
        var second = table.Merge("A4:C1:38:00:00:01", Humidity)!.Value;

        second.IsNew.Should().BeFalse();
        second.Merged.CapsGrew.Should().BeTrue();
        second.Merged.Telemetry.Keys.Should().BeEquivalentTo("temperature", "humidity");
    }

    [Fact]
    public void SensorSilentPastTheIdleTtl_IsForgotten_AndReturnsAsNew()
    {
        var clock = new ManualClock();
        var table = new BleSensorTable(clock, idleTtl: TimeSpan.FromMinutes(60));
        table.Merge("A4:C1:38:00:00:01", Temperature);

        for (var minute = 0; minute < 180; minute += 5)
        {
            clock.Now += TimeSpan.FromMinutes(5);
            table.Merge("A4:C1:38:00:00:02", Humidity);
        }

        table.Count.Should().Be(1);
        var back = table.Merge("A4:C1:38:00:00:01", Humidity)!.Value;
        back.IsNew.Should().BeTrue();
        back.Merged.Telemetry.Should().NotContainKey("temperature", "a forgotten sensor starts from a fresh snapshot");
    }

    [Fact]
    public void BeyondCapacity_TheLeastRecentlyHeardSensorMakesRoom()
    {
        var clock = new ManualClock();
        var table = new BleSensorTable(clock, capacity: 3);
        foreach (var mac in new[] { "01", "02", "03" })
        {
            table.Merge($"A4:C1:38:00:00:{mac}", Temperature);
            clock.Now += TimeSpan.FromSeconds(1);
        }
        table.Merge("A4:C1:38:00:00:01", Humidity);
        clock.Now += TimeSpan.FromSeconds(1);

        table.Merge("A4:C1:38:00:00:04", Temperature);

        table.Count.Should().Be(3);
        table.Merge("A4:C1:38:00:00:02", Empty).Should().BeNull("the least recently heard sensor was dropped");
        table.Merge("A4:C1:38:00:00:01", Empty).Should().NotBeNull();
    }
}
