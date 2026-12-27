using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.BambuLab.Canonical;
using Reeve.Plugins.BambuLab.Protocol;

namespace Reeve.Plugins.BambuLab.Tests;

public sealed class BambuCommandTranslatorTests
{
    private static readonly BambuLabConfig Config = Fixture.Config();

    private static string PrinterId => BambuDevices.Printer(Fixture.Serial);

    private static List<JsonObject> Translate(string fixture, string sourceId, DeviceType type, params DeviceCommandValue[] values) =>
        BambuCommandTranslator
            .Translate(Config, Fixture.Snapshot(fixture), new BambuRequests(), sourceId, new DeviceCommand(type, values))
            .Select(request => JsonNode.Parse(request.Payload)!.AsObject())
            .ToList();

    [Theory]
    [InlineData(ApplianceCommandTokens.Pause, "pause")]
    [InlineData(ApplianceCommandTokens.Resume, "resume")]
    [InlineData(ApplianceCommandTokens.Stop, "stop")]
    public void A_job_command_becomes_the_printers_print_command(string token, string wire)
    {
        var sent = Translate("x1c", PrinterId, DeviceType.Appliance, DeviceCommandValue.Enum(BambuKeys.Command, token));

        sent.Should().ContainSingle();
        ((string?)sent[0]["print"]!["command"]).Should().Be(wire);
        ((string?)sent[0]["print"]!["sequence_id"]).Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Starting_a_print_is_refused_because_the_printer_has_no_such_command()
    {
        var translate = () => Translate("x1c", PrinterId, DeviceType.Appliance,
            DeviceCommandValue.Enum(BambuKeys.Command, ApplianceCommandTokens.Start));

        translate.Should().Throw<InvalidOperationException>().WithMessage("*Nothing was sent*");
    }

    [Fact]
    public void A_speed_profile_becomes_its_level()
    {
        var sent = Translate("x1c", PrinterId, DeviceType.Appliance, DeviceCommandValue.OpenEnum(BambuKeys.Mode, "ludicrous"));

        ((string?)sent.Single()["print"]!["command"]).Should().Be("print_speed");
        ((string?)sent.Single()["print"]!["param"]).Should().Be("4");
    }

    [Fact]
    public void A_bed_target_becomes_a_gcode_line()
    {
        var sent = Translate("x1c", PrinterId, DeviceType.Appliance,
            DeviceCommandValue.Number("appliance.channels[1].targetTemperature", 65.4));

        ((string?)sent.Single()["print"]!["command"]).Should().Be("gcode_line");
        ((string?)sent.Single()["print"]!["param"]).Should().Be("M140 S65\n");
    }

    [Fact]
    public void A_nozzle_target_becomes_a_gcode_line()
    {
        var sent = Translate("x1c", PrinterId, DeviceType.Appliance,
            DeviceCommandValue.Number("appliance.channels[0].targetTemperature", 210));

        ((string?)sent.Single()["print"]!["param"]).Should().Be("M104 S210\n");
    }

    [Theory]
    [InlineData("appliance.channels[1].targetTemperature", 121)]
    [InlineData("appliance.channels[1].targetTemperature", -1)]
    [InlineData("appliance.channels[2].targetTemperature", 40)]
    [InlineData("appliance.channels[7].targetTemperature", 40)]
    [InlineData("appliance.channels[1].currentTemperature", 40)]
    public void A_temperature_the_printer_cannot_take_is_refused(string key, double value)
    {
        var translate = () => Translate("x1c", PrinterId, DeviceType.Appliance, DeviceCommandValue.Number(key, value));

        translate.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_command_with_one_bad_value_sends_none_of_its_values()
    {
        var translate = () => Translate("x1c", PrinterId, DeviceType.Appliance,
            DeviceCommandValue.Enum(BambuKeys.Command, ApplianceCommandTokens.Pause),
            DeviceCommandValue.Number("appliance.channels[1].targetTemperature", 500));

        translate.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(true, "on")]
    [InlineData(false, "off")]
    public void The_light_switch_becomes_a_led_control(bool on, string mode)
    {
        var sent = Translate("x1c", BambuDevices.ChamberLight(Fixture.Serial), DeviceType.Light,
            DeviceCommandValue.Toggle(BambuKeys.LightIsOn, on));

        sent.Should().ContainSingle();
        var system = sent[0]["system"]!;
        ((string?)system["command"]).Should().Be("ledctrl");
        ((string?)system["led_node"]).Should().Be("chamber_light");
        ((string?)system["led_mode"]).Should().Be(mode);
    }

    [Theory]
    [InlineData("part-cooling", 100.0, "M106 P1 S255\n")]
    [InlineData("auxiliary", 44.0, "M106 P2 S102\n")]
    [InlineData("chamber", 0.0, "M106 P3 S0\n")]
    public void A_fan_speed_becomes_a_fan_gcode_in_ten_percent_steps(string fan, double percent, string gcode)
    {
        var sent = Translate("x1c", $"bambu:{Fixture.Serial}:fan:{fan}", DeviceType.Fan,
            DeviceCommandValue.Number(BambuKeys.FanPercent, percent));

        ((string?)sent.Single()["print"]!["param"]).Should().Be(gcode);
    }

    [Fact]
    public void Switching_a_fan_off_wins_over_a_speed_in_the_same_command()
    {
        var sent = Translate("x1c", BambuDevices.Fan(Fixture.Serial, BambuFan.PartCooling), DeviceType.Fan,
            DeviceCommandValue.Number(BambuKeys.FanPercent, 80),
            DeviceCommandValue.Toggle(BambuKeys.FanIsOn, false));

        ((string?)sent.Single()["print"]!["param"]).Should().Be("M106 P1 S0\n");
    }

    [Fact]
    public void Switching_a_fan_on_without_a_speed_runs_it_at_full_speed()
    {
        var sent = Translate("x1c", BambuDevices.Fan(Fixture.Serial, BambuFan.Chamber), DeviceType.Fan,
            DeviceCommandValue.Toggle(BambuKeys.FanIsOn, true));

        ((string?)sent.Single()["print"]!["param"]).Should().Be("M106 P3 S255\n");
    }

    [Fact]
    public void A_fan_speed_out_of_range_is_refused()
    {
        var translate = () => Translate("x1c", BambuDevices.Fan(Fixture.Serial, BambuFan.Chamber), DeviceType.Fan,
            DeviceCommandValue.Number(BambuKeys.FanPercent, 140));

        translate.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_printer_that_wants_signed_commands_gets_none()
    {
        var translate = () => Translate("h2d", PrinterId, DeviceType.Appliance,
            DeviceCommandValue.Enum(BambuKeys.Command, ApplianceCommandTokens.Resume));

        translate.Should().Throw<InvalidOperationException>().WithMessage("*Developer Mode*");
    }

    [Theory]
    [InlineData("bambu:00M00A000000000:camera")]
    [InlineData("bambu:00M00A000000000:ams:0")]
    [InlineData("bambu:OTHER")]
    public void A_device_without_controls_takes_no_command(string sourceId)
    {
        var translate = () => Translate("x1c", sourceId, DeviceType.Light, DeviceCommandValue.Toggle(BambuKeys.LightIsOn, true));

        translate.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Both_chamber_lights_are_switched_when_the_printer_has_two()
    {
        var snapshot = Fixture.Snapshot("h2d") with { SignatureRequired = false };

        var sent = BambuCommandTranslator.Translate(
            Config, snapshot, new BambuRequests(), BambuDevices.ChamberLight(Fixture.Serial),
            DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(BambuKeys.LightIsOn, false)));

        sent.Select(request => (string?)JsonNode.Parse(request.Payload)!["system"]!["led_node"]).Should().Equal("chamber_light", "chamber_light2");
    }
}
