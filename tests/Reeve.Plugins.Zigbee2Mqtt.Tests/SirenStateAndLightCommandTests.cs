using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Zigbee2Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class SirenStateAndLightCommandTests
{
    private const string WarningSiren = """
        {"ieee_address":"0x00124b0001","friendly_name":"hall_siren","type":"EndDevice",
         "definition":{"model":"SRAC-23B-ZBSR","vendor":"Vendor","exposes":[
           {"type":"composite","name":"warning","property":"warning","access":2,"features":[
             {"type":"enum","name":"mode","property":"mode","access":2,"values":["stop","burglar","fire"]},
             {"type":"enum","name":"level","property":"level","access":2,"values":["low","medium","high","very_high"]},
             {"type":"binary","name":"strobe","property":"strobe","access":2,"value_on":true,"value_off":false},
             {"type":"numeric","name":"duration","property":"duration","access":2,"unit":"s"}]}]}}
        """;

    private const string PlainSiren = """
        {"ieee_address":"0x00124b0002","friendly_name":"yard_siren","type":"EndDevice",
         "definition":{"model":"S1","vendor":"Vendor","exposes":[
           {"type":"binary","name":"alarm","property":"alarm","access":7,"value_on":true,"value_off":false},
           {"type":"numeric","name":"volume","property":"volume","access":7,"value_min":0,"value_max":100},
           {"type":"numeric","name":"duration","property":"duration","access":7,"unit":"s"}]}}
        """;

    private const string DimmableLight = """
        {"ieee_address":"0x00124b0003","friendly_name":"desk_lamp","type":"Router",
         "definition":{"model":"L1","vendor":"Vendor","exposes":[
           {"type":"light","features":[
             {"type":"binary","name":"state","property":"state","access":7,"value_on":"ON","value_off":"OFF","value_toggle":"TOGGLE"},
             {"type":"numeric","name":"brightness","property":"brightness","access":7,"value_min":0,"value_max":254}]},
           {"type":"enum","name":"effect","property":"effect","access":2,"values":["blink","breathe"]},
           {"type":"numeric","name":"transition","property":"transition","access":2,"unit":"s"}]}}
        """;

    private static TypedDiscoveredDevice Discover(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Zigbee2MqttPlugin.ParseTypedDiscoveredDevice(doc.RootElement)!;
    }

    private static CanonicalDevice? ParseState(string json, string payload)
    {
        var discovered = Discover(json);
        return Zigbee2MqttStateParser.Parse(discovered, Guid.Empty, discovered.SourceId, discovered.FriendlyName, payload,
            online: true, lastUpdateUtc: null);
    }

    [Fact]
    public void A_running_warning_is_reported_with_its_tone_level_strobe_and_duration()
    {
        var siren = ParseState(WarningSiren, """{"warning":{"mode":"burglar","level":"high","strobe":true,"duration":30}}""")
            .Should().BeOfType<SirenDevice>().Subject;

        siren.IsOn.Should().BeTrue();
        siren.Tone.Should().Be("burglar");
        siren.Volume.Should().NotBeNull();
        siren.Strobe.Should().BeTrue();
        siren.Duration.Should().Be(30);
    }

    [Fact]
    public void A_stopped_warning_is_reported_as_off_without_a_tone()
    {
        var siren = ParseState(WarningSiren, """{"warning":{"mode":"stop"}}""").Should().BeOfType<SirenDevice>().Subject;

        siren.IsOn.Should().BeFalse();
        siren.Tone.Should().BeNull();
    }

    [Fact]
    public void A_payload_without_a_warning_object_reports_the_siren_as_off()
    {
        var siren = ParseState(WarningSiren, """{"linkquality":90}""").Should().BeOfType<SirenDevice>().Subject;

        siren.IsOn.Should().BeFalse();
        siren.Tone.Should().BeNull();
        siren.Volume.Should().BeNull();
    }

    [Fact]
    public void A_plain_siren_reports_its_alarm_volume_and_duration()
    {
        var siren = ParseState(PlainSiren, """{"alarm":true,"volume":70,"duration":12}""")
            .Should().BeOfType<SirenDevice>().Subject;

        siren.IsOn.Should().BeTrue();
        siren.Volume.Should().Be(70);
        siren.Duration.Should().Be(12);
    }

    [Fact]
    public void A_light_effect_and_transition_are_sent_with_the_command()
    {
        var wire = Zigbee2MqttCommandTranslator.Translate(
            new DeviceCommand(DeviceType.Light,
            [
                DeviceCommandValue.Toggle("light.isOn", true),
                DeviceCommandValue.Text("light.effect", "blink"),
                DeviceCommandValue.Number("light.transition", 2),
            ]),
            Discover(DimmableLight));

        wire["state"].Should().Be("ON");
        wire["effect"].Should().Be("blink");
        wire["transition"].Should().Be(2.0);
    }
}
