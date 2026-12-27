using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.UniFiProtect.Protocol;

namespace Reeve.Plugins.UniFiProtect.Tests;

public sealed class ProtectProjectionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_766_800_000);

    private static JsonObject Parse(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Theory]
    [InlineData(1, 17)]
    [InlineData(2, 33)]
    [InlineData(3, 50)]
    [InlineData(4, 67)]
    [InlineData(5, 83)]
    [InlineData(6, 100)]
    public void Every_led_level_maps_to_a_percentage_that_maps_back_to_it(int level, int percent)
    {
        ProtectVocabulary.LedLevelToPercent(level).Should().Be(percent);
        ProtectVocabulary.PercentToLedLevel(percent).Should().Be(level);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(8, 1)]
    [InlineData(9, 1)]
    [InlineData(26, 2)]
    [InlineData(100, 6)]
    public void A_brightness_between_levels_goes_to_the_nearest_level_and_never_below_the_first(int percent, int level)
        => ProtectVocabulary.PercentToLedLevel(percent).Should().Be(level);

    [Fact]
    public void The_brightness_range_a_light_declares_is_the_range_its_levels_cover()
    {
        var light = Parse("""{"name":"L","state":"CONNECTED","isLightOn":true,"lightDeviceSettings":{"ledLevel":1}}""");
        var device = new ProtectDeviceRef(ProtectDeviceKind.Light, "1");

        var declared = (DiscoveredLightDevice)ProtectProjection.Discovered(device, light);
        var state = (LightDevice)ProtectProjection.Canonical(device, light, motion: false, Now);

        (declared.Brightness!.MinValue, declared.Brightness.MaxValue).Should().Be((17, 100));
        state.Brightness.Should().Be(17);
    }

    [Fact]
    public void A_reading_the_console_reports_as_null_stays_absent_and_is_not_zero()
    {
        var sensor = Parse(
            """
            {"name":"S","state":"CONNECTED","mountType":"none",
             "featureFlags":{"temperature":{"channelCount":1},"humidity":{"channelCount":1}},
             "temperatureSettings":{"isEnabled":true},"humiditySettings":{"isEnabled":true},
             "stats":{"temperature":{"value":null},"humidity":{"value":140}},
             "wirelessConnectionState":{"batteryStatus":{"percentage":null,"isLow":false}}}
            """);

        var state = (SensorDevice)ProtectProjection.Canonical(
            new ProtectDeviceRef(ProtectDeviceKind.Sensor, "1"), sensor, motion: false, Now);

        (state.Temperature, state.Humidity, state.BatteryLevel).Should().Be((null, null, null));
        state.BatteryLow.Should().BeFalse();
    }

    [Fact]
    public void A_measurement_switched_off_in_the_sensor_settings_is_not_declared()
    {
        var sensor = Parse(
            """
            {"name":"S","mountType":"door",
             "featureFlags":{"temperature":{"channelCount":1},"motion":{"channelCount":1},"open":{"channelCount":1}},
             "temperatureSettings":{"isEnabled":false},"motionSettings":{"isEnabled":true}}
            """);

        var declared = (DiscoveredSensorDevice)ProtectProjection.Discovered(
            new ProtectDeviceRef(ProtectDeviceKind.Sensor, "1"), sensor);

        declared.Temperature.Should().BeNull();
        declared.MotionDetected.Should().NotBeNull();
        declared.ContactOpen.Should().NotBeNull();
        declared.BatteryLevel.Should().BeNull();
    }

    [Fact]
    public void A_device_without_a_name_is_called_by_its_model()
    {
        ProtectProjection.Name(ProtectDeviceKind.Camera, Parse("""{"name":null,"type":"UVC G5 Bullet"}"""))
            .Should().Be("UVC G5 Bullet");
        ProtectProjection.Name(ProtectDeviceKind.Sensor, Parse("""{"name":"","type":null}""")).Should().Be("UniFi sensor");
    }

    [Theory]
    [InlineData("CONNECTED", true)]
    [InlineData("CONNECTING", false)]
    [InlineData("DISCONNECTED", false)]
    public void Only_a_connected_device_is_online(string state, bool online)
        => ProtectProjection.Online(Parse($$"""{"state":"{{state}}"}""")).Should().Be(online);

    [Fact]
    public void A_forced_hdr_mode_reads_as_hdr_on()
    {
        var camera = Parse("""{"name":"C","state":"CONNECTED","hdrType":"on","featureFlags":{"hasHdr":true}}""");

        var state = (CameraDevice)ProtectProjection.Canonical(
            new ProtectDeviceRef(ProtectDeviceKind.Camera, "1"), camera, motion: true, Now);

        state.HdrMode.Should().BeTrue();
        state.Motion.Should().BeTrue();
        state.LastUpdateUtc.Should().Be(Now);
    }

    [Fact]
    public void A_nested_change_replaces_only_the_members_it_names()
    {
        var state = Parse("""{"a":{"b":1,"c":{"d":2,"e":3}},"list":[1,2],"gone":5}""");

        ProtectJson.MergeInto(state, Parse("""{"a":{"c":{"d":9}},"list":[7],"gone":null}"""));

        state.ToJsonString().Should().Be("""{"a":{"b":1,"c":{"d":9,"e":3}},"list":[7],"gone":null}""");
    }

    [Theory]
    [InlineData("camera-66d025b301ebc903e80003ea", ProtectDeviceKind.Camera, "66d025b301ebc903e80003ea")]
    [InlineData("light-a-b", ProtectDeviceKind.Light, "a-b")]
    public void A_source_id_names_the_kind_and_the_console_id(string sourceId, object kind, string id)
        => ProtectDeviceRef.FromSourceId(sourceId).Should().Be(new ProtectDeviceRef((ProtectDeviceKind)kind, id));

    [Theory]
    [InlineData("chime-1")]
    [InlineData("camera-")]
    [InlineData("camera-../x")]
    [InlineData("camera-a/b")]
    [InlineData("camera-a?b")]
    public void A_source_id_that_could_address_anything_else_on_the_console_is_not_a_device(string sourceId)
        => ProtectDeviceRef.FromSourceId(sourceId).Should().BeNull();
}
