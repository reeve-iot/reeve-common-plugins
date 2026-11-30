using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Zigbee2Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class ContactSensorTests
{
    private static readonly Guid DeviceId = Guid.Parse("11111111-1111-1111-1111-111111111111");


    [Fact]
    public void ParseSensor_ContactTrue_YieldsContactOpenFalse()
    {
        var discovered = ContactSensorDevice();
        var result = Zigbee2MqttStateParser.Parse(
            discovered,
            DeviceId,
            sourceId: "0xcontact01",
            friendlyName: "front_door",
            rawPayload: """{"contact": true}""",
            online: true,
            lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>("contact-only device maps to SensorDevice");
        var sensor = (SensorDevice)result!;
        sensor.ContactOpen.Should().Be(false,
            "z2m contact:true = magnet present = CLOSED ⇒ ContactOpen = false (inverted)");
    }

    [Fact]
    public void ParseSensor_ContactFalse_YieldsContactOpenTrue()
    {
        var discovered = ContactSensorDevice();
        var result = Zigbee2MqttStateParser.Parse(
            discovered,
            DeviceId,
            sourceId: "0xcontact01",
            friendlyName: "front_door",
            rawPayload: """{"contact": false}""",
            online: true,
            lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.ContactOpen.Should().Be(true,
            "z2m contact:false = magnet absent = OPEN ⇒ ContactOpen = true (inverted)");
    }

    [Fact]
    public void ParseSensor_ContactKeyAbsent_YieldsContactOpenNull()
    {
        var discovered = ContactSensorDevice();
        var result = Zigbee2MqttStateParser.Parse(
            discovered,
            DeviceId,
            sourceId: "0xcontact01",
            friendlyName: "front_door",
            rawPayload: """{}""",
            online: true,
            lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.ContactOpen.Should().BeNull(
            "an absent payload key means the value has not been reported yet; ContactOpen stays null");
    }

    [Fact]
    public void ParseSensor_NoContactFeatureInDiscovery_YieldsContactOpenNull()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xtemp01", "bedroom_sensor", SourceTopic: "zigbee2mqtt/bedroom_sensor",
            Temperature: new DiscoveredNumericFeature("temperature", "Temperature", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered,
            DeviceId,
            sourceId: "0xtemp01",
            friendlyName: "bedroom_sensor",
            rawPayload: """{"temperature": 21.5, "contact": false}""",
            online: true,
            lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.ContactOpen.Should().BeNull(
            "without a ContactOpen discovery feature the parser must NOT read the `contact` key");
    }


    [Fact]
    public void ClassifyAndMap_ContactExpose_YieldsContactOpenDescriptorFeature_Controllable_False()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "contact", Property = "contact", Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xdoor01", "front_door", "zigbee2mqtt/front_door", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>(
            "a `contact`-only expose maps to a SensorDevice");
        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.ContactOpen.Should().NotBeNull(
            "the `contact` expose must produce a ContactOpen descriptor feature");
        sensor.ContactOpen!.StateKey.Should().Be("contact",
            "the StateKey must match the z2m payload key");
        sensor.ContactOpen.IsControllable.Should().BeFalse(
            "a contact sensor is read-only");
    }

    [Fact]
    public void ClassifyAndMap_NoContactExpose_ContactOpenIsNull()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "temperature", Property = "temperature", Access = 1 },
            new() { Type = "numeric", Name = "humidity", Property = "humidity", Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xtemp02", "living_room_temp", "zigbee2mqtt/living_room_temp", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.ContactOpen.Should().BeNull(
            "a temperature/humidity sensor has no `contact` expose; ContactOpen must remain null");
    }

    [Fact]
    public void ClassifyAndMap_ContactExpose_WithTemperature_BothFeaturesPresent()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "temperature", Property = "temperature", Access = 1 },
            new() { Type = "binary", Name = "contact", Property = "contact", Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xmulti01", "combo_sensor", "zigbee2mqtt/combo_sensor", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.Temperature.Should().NotBeNull("temperature expose must be captured");
        sensor.ContactOpen.Should().NotBeNull("contact expose must be captured alongside temperature");
        sensor.ContactOpen!.IsControllable.Should().BeFalse();
    }


    private static DiscoveredSensorDevice ContactSensorDevice() =>
        new(
            SourceId: "0xcontact01",
            FriendlyName: "front_door",
            SourceTopic: "zigbee2mqtt/front_door",
            ContactOpen: new DiscoveredToggleFeature("contact", "Contact", IsControllable: false));
}
