using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Tests;

public sealed class RefrigeratorTests
{
    [Fact]
    public async Task A_door_that_opens_is_pushed_and_the_compartments_keep_their_temperatures()
    {
        await using var rig = await Rig.StartedAsync("refrigerator");

        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse("""{"doorStatus":[{"locationName":"MAIN","doorState":"OPEN"}]}""")!);
        await rig.UntilStateAsync<SensorDevice>(state => state.ContactOpen == true, "the open door", ":door");
        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse("""{"doorStatus":[{"locationName":"MAIN","doorState":"CLOSE"}]}""")!);
        await rig.UntilStateAsync<SensorDevice>(state => state.ContactOpen == false, "the closed door", ":door");

        rig.State<ApplianceDevice>().Channels!.Select(channel => channel.TargetTemperature).Should().Equal(5, -23);
    }

    [Fact]
    public async Task A_report_for_one_compartment_leaves_the_other()
    {
        await using var rig = await Rig.StartedAsync("refrigerator");

        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse(
            """{"temperatureInUnits":[{"locationName":"FREEZER","targetTemperatureC":-18,"unit":"C"}]}""")!);

        await rig.UntilStateAsync<ApplianceDevice>(
            state => state.Channels!.Select(channel => channel.TargetTemperature).SequenceEqual([5, -18]), "the new freezer temperature");
    }

    [Fact]
    public async Task A_report_in_fahrenheit_alone_is_shown_in_celsius()
    {
        await using var rig = await Rig.StartedAsync("refrigerator");

        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse(
            """{"temperatureInUnits":[{"locationName":"FRIDGE","targetTemperatureF":37,"unit":"F"}]}""")!);

        await rig.UntilStateAsync<ApplianceDevice>(state => state.Channels![0].TargetTemperature == 2.8, "37 °F");
    }

    [Fact]
    public async Task A_new_target_temperature_shows_once_lg_reports_it()
    {
        await using var rig = await Rig.StartedAsync("refrigerator");

        await rig.SendAsync(DeviceType.Appliance,
            DeviceCommandValue.Number("appliance.channels[1].targetTemperature", 2.4),
            DeviceCommandValue.Number("appliance.channels[2].targetTemperature", -16));

        await rig.UntilStateAsync<ApplianceDevice>(
            state => state.Channels!.Select(channel => channel.TargetTemperature).SequenceEqual([2, -16]), "both compartments");
        rig.Cloud.Controls().Should().HaveCount(2);
    }

    [Fact]
    public async Task A_report_of_one_of_two_commanded_compartments_does_not_save_the_reading_and_one_of_both_does()
    {
        await using var rig = new Rig("refrigerator") { ConfirmationDelay = TimeSpan.FromMinutes(5) };
        rig.Cloud.PublishesReports = false;
        await rig.StartAsync();
        var reads = rig.CallsTo("/state");
        var both = () => rig.SendAsync(DeviceType.Appliance,
            DeviceCommandValue.Number("appliance.channels[1].targetTemperature", 2),
            DeviceCommandValue.Number("appliance.channels[2].targetTemperature", -18));

        await both();
        await ReportAsync(rig, "FREEZER", -18);
        await rig.PassAsync(TimeSpan.FromMinutes(6), () => rig.CallsTo("/state") == reads + 1, "the reading");

        await rig.SendAsync(DeviceType.Appliance,
            DeviceCommandValue.Number("appliance.channels[1].targetTemperature", 4),
            DeviceCommandValue.Number("appliance.channels[2].targetTemperature", -20));
        await ReportAsync(rig, "FREEZER", -20);
        await ReportAsync(rig, "FRIDGE", 4);
        await rig.StepAsync(TimeSpan.FromMinutes(6));
        rig.CallsTo("/state").Should().Be(reads + 1);
    }

    private static async Task ReportAsync(Rig rig, string location, int celsius)
    {
        await rig.Cloud.ReportAsync(rig.Appliance, new JsonObject
        {
            ["temperatureInUnits"] = new JsonArray(new JsonObject { ["locationName"] = location, ["targetTemperatureC"] = celsius, ["unit"] = "C" }),
        });
        await rig.UntilStateAsync<ApplianceDevice>(state => state.Channels!.Any(channel => channel.TargetTemperature == celsius), location);
    }

    [Theory]
    [InlineData("appliance.channels[1].targetTemperature", 7, "*from 0 to 6 °C*")]
    [InlineData("appliance.channels[2].targetTemperature", -15, "*from -24 to -16 °C*")]
    [InlineData("appliance.channels[3].targetTemperature", 3, "*not sent*")]
    public async Task A_temperature_the_refrigerator_cannot_take_is_not_sent(string key, double value, string message)
    {
        await using var rig = await Rig.StartedAsync("refrigerator");

        var command = () => rig.SendAsync(DeviceType.Appliance, DeviceCommandValue.Number(key, value));

        await command.Should().ThrowAsync<NotSupportedException>().WithMessage(message);
        rig.Cloud.Controls().Should().BeEmpty();
    }

    [Fact]
    public async Task What_the_profile_does_not_let_lg_set_is_shown_but_takes_no_command()
    {
        await using var rig = new Rig("refrigerator");
        var properties = rig.Appliance.Profile["property"]!;
        properties["refrigeration"]!["expressMode"]!["mode"] = new JsonArray("r");
        properties["temperatureInUnits"]![0]!["targetTemperatureC"]!["mode"] = new JsonArray("r");
        await rig.StartAsync();

        rig.Described<DiscoveredSwitchDevice>(":express").Channels.Select(channel => channel.IsControllable).Should().Equal(false, true, true);
        rig.Described<DiscoveredApplianceDevice>().Channels!.Select(channel => channel.Members!.Single().IsControllable).Should().Equal(false, true);
        var express = () => rig.SendAsync(DeviceType.Switch, ":express", DeviceCommandValue.Toggle("switch.channels[1].isOn", false));
        var fridge = () => rig.SendAsync(DeviceType.Appliance, DeviceCommandValue.Number("appliance.channels[1].targetTemperature", 3));

        await express.Should().ThrowAsync<NotSupportedException>();
        await fridge.Should().ThrowAsync<NotSupportedException>();
        rig.Cloud.Controls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_refrigerator_without_a_door_sensor_or_express_functions_is_one_device()
    {
        await using var rig = new Rig("refrigerator");
        var properties = rig.Appliance.Profile["property"]!.AsObject();
        properties.Remove("doorStatus");
        properties.Remove("refrigeration");
        await rig.StartAsync();

        rig.Sink.Discovered.Select(device => device.SourceId).Distinct().Should().Equal(rig.Source);
    }

    [Fact]
    public async Task A_convertible_compartment_is_a_third_one()
    {
        await using var rig = new Rig("refrigerator");
        foreach (var compartments in new[] { rig.Appliance.Profile["property"]!["temperatureInUnits"]!, rig.Appliance.State["temperatureInUnits"]! })
        {
            var convertible = compartments[1]!.DeepClone();
            convertible["locationName"] = "CONVERTIBLE";
            compartments.AsArray().Add(convertible);
        }

        await rig.StartAsync();
        await rig.SendAsync(DeviceType.Appliance, DeviceCommandValue.Number("appliance.channels[3].targetTemperature", -17));

        await rig.UntilStateAsync<ApplianceDevice>(
            state => state.Channels!.Select(channel => (channel.Label, channel.TargetTemperature))
                .SequenceEqual([("Fridge", 5), ("Freezer", -23), ("Convertible compartment", -17)]), "the convertible compartment");
    }

    [Fact]
    public async Task An_open_door_alert_is_an_event_of_the_refrigerator()
    {
        await using var rig = await Rig.StartedAsync("refrigerator");

        await rig.Cloud.NotifyAsync(rig.Appliance, "DOOR_IS_OPEN");

        await rig.Signal.UntilAsync(() => rig.Sink.DeviceEvents.Count == 1, "the alert");
    }
}
