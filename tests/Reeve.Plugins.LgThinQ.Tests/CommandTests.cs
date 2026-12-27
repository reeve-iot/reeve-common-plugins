using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.LgThinQ.Simulator;

namespace Reeve.Plugins.LgThinQ.Tests;

public sealed class CommandTests
{
    [Fact]
    public async Task A_mode_for_an_air_conditioner_that_is_off_switches_it_on_first()
    {
        await using var rig = new Rig("air_conditioner");
        rig.Appliance.State["operation"]!["airConOperationMode"] = "POWER_OFF";
        await rig.StartAsync();
        rig.State<ClimateDevice>().Should().BeEquivalentTo(new { Mode = "system_off", TargetTemperature = (double?)null });

        await rig.SendAsync(DeviceType.Climate,
            DeviceCommandValue.Number("climate.targetTemperature", 22), DeviceCommandValue.Enum("climate.mode", "cool"));

        rig.Cloud.Controls().Select(control => control.ToJsonString()).Should().Equal(
            """{"operation":{"airConOperationMode":"POWER_ON"}}""",
            """{"airConJobMode":{"currentJobMode":"COOL"}}""",
            """{"temperatureInUnits":{"coolTargetTemperature":22,"unit":"C"}}""");
        await rig.UntilStateAsync<ClimateDevice>(state => state is { Mode: "cool", TargetTemperature: 22 }, "cooling to 22");
    }

    [Fact]
    public async Task Switching_on_an_air_conditioner_that_already_runs_is_no_failure()
    {
        await using var rig = new Rig("air_conditioner");
        rig.Cloud.PublishesReports = false;
        rig.Appliance.State["operation"]!["airConOperationMode"] = "POWER_OFF";
        await rig.StartAsync();
        rig.Appliance.State["operation"]!["airConOperationMode"] = "POWER_ON";

        await rig.SendAsync(DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", "dry"));

        ((string?)rig.Appliance.State["airConJobMode"]!["currentJobMode"]).Should().Be("AIR_DRY");
    }

    [Fact]
    public async Task A_target_temperature_between_two_steps_is_rounded_and_one_out_of_range_is_not_sent()
    {
        await using var rig = await Rig.StartedAsync("air_conditioner");

        await rig.SendAsync(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 21.4));
        var tooWarm = () => rig.SendAsync(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 31));

        await tooWarm.Should().ThrowAsync<NotSupportedException>().WithMessage("*from 18 to 30 °C*not sent*");
        rig.Cloud.Controls().Single()["temperatureInUnits"]!["coolTargetTemperature"]!.ToJsonString().Should().Be("21");
    }

    [Fact]
    public async Task A_mode_without_a_setpoint_takes_no_target_temperature()
    {
        await using var rig = await Rig.StartedAsync("air_conditioner");
        await rig.SendAsync(DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", "dry"));
        await rig.UntilStateAsync<ClimateDevice>(state => state is { Mode: "dry", TargetTemperature: null }, "drying");

        var warmer = () => rig.SendAsync(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 22));

        await warmer.Should().ThrowAsync<NotSupportedException>().WithMessage("*present mode*");
        rig.Cloud.Controls().Should().ContainSingle();
    }

    [Fact]
    public async Task A_refused_value_keeps_the_rest_of_the_command_from_being_sent()
    {
        await using var rig = await Rig.StartedAsync("air_conditioner");

        var command = () => rig.SendAsync(DeviceType.Climate,
            DeviceCommandValue.Enum("climate.mode", "dry"), DeviceCommandValue.Enum("climate.fanMode", "turbo"));

        await command.Should().ThrowAsync<NotSupportedException>();
        rig.Cloud.Controls().Should().BeEmpty();
    }

    [Fact]
    public async Task Changing_the_lamp_right_after_the_fan_keeps_the_new_fan_speed()
    {
        await using var rig = new Rig("hood");
        rig.Cloud.PublishesReports = false;
        await rig.StartAsync();

        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));
        await rig.SendAsync(DeviceType.Light, ":lamp", DeviceCommandValue.Toggle("light.isOn", false));

        rig.Appliance.State.ToJsonString().Should().Be("""{"ventilation":{"fanSpeed":5},"lamp":{"lampBrightness":0}}""");
        await rig.UntilStateAsync<FanDevice>(state => state.Percent == 100, "the fan as LG reads it");
        await rig.UntilStateAsync<LightDevice>(state => !state.IsOn, "the lamp as LG reads it", ":lamp");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(30, 2)]
    [InlineData(100, 5)]
    public async Task A_fan_percentage_above_zero_never_switches_the_hood_off(int percent, int speed)
    {
        await using var rig = await Rig.StartedAsync("hood");

        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", percent));

        rig.Appliance.State["ventilation"]!["fanSpeed"]!.ToJsonString().Should().Be($"{speed}");
    }

    [Fact]
    public async Task A_washer_with_remote_start_off_says_so()
    {
        await using var rig = await Rig.StartedAsync("washer");
        rig.Appliance.RemoteStartOff = true;

        var start = () => rig.SendAsync(DeviceType.Appliance, DeviceCommandValue.Enum("appliance.command", "start"));

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*remote start*2301*was not carried out*");
    }

    [Theory]
    [InlineData("2209")]
    [InlineData("unreadable")]
    public async Task An_answer_that_leaves_the_outcome_open_is_reported_as_unconfirmed(string code)
    {
        await using var rig = await Rig.StartedAsync("washer");
        rig.Cloud.ErrorFor = call => call.Method == "POST" ? code : null;

        var start = () => rig.SendAsync(DeviceType.Appliance, DeviceCommandValue.Enum("appliance.command", "start"));

        await start.Should().ThrowAsync<TimeoutException>().WithMessage("*not known whether*");
    }

    [Fact]
    public async Task A_failure_after_the_first_part_says_how_much_was_done()
    {
        await using var rig = await Rig.StartedAsync("air_conditioner");
        rig.Cloud.ErrorFor = call => call.Body?.Contains("airFlow", StringComparison.Ordinal) == true ? "2208" : null;

        var command = () => rig.SendAsync(DeviceType.Climate,
            DeviceCommandValue.Enum("climate.mode", "dry"), DeviceCommandValue.Enum("climate.fanMode", "low"));

        await command.Should().ThrowAsync<TimeoutException>().WithMessage("*1 of 2 parts*");
        await rig.UntilStateAsync<ClimateDevice>(state => state.Mode == "dry", "the part that was carried out");
    }

    [Fact]
    public async Task A_command_the_appliance_ignores_leaves_its_real_state()
    {
        await using var rig = await Rig.StartedAsync("hood");
        rig.Appliance.IgnoresCommands = true;
        var published = rig.Sink.CanonicalStateChanges.Count;
        var reads = rig.CallsTo("/state");

        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));

        await rig.Signal.UntilAsync(() => rig.CallsTo("/state") > reads && rig.Sink.CanonicalStateChanges.Count >= published + 2, "the state read after the command");
        rig.Sink.CanonicalStateChanges.Select(change => change.State).OfType<FanDevice>().Should().OnlyContain(fan => fan.Percent == 20);
    }

    private static readonly TimeSpan Confirmation = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task A_reading_that_falls_due_during_another_one_follows_at_once()
    {
        await using var rig = new Rig("washer", "hood") { ConfirmationDelay = Confirmation };
        rig.Cloud.PublishesReports = false;
        await rig.StartAsync();
        var hood = rig.Cloud.Appliances[1];
        await rig.SendAsync(DeviceType.Appliance, DeviceCommandValue.Enum("appliance.command", "start"));
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await SendAsync(rig, hood, 100);
        await rig.StepAsync(TimeSpan.Zero);
        rig.Cloud.ErrorFor = call =>
        {
            if (call.Path == $"/devices/{rig.Appliance.Id}/state")
            {
                rig.Clock.Advance(TimeSpan.FromMinutes(1));
            }

            return null;
        };

        rig.Clock.Advance(TimeSpan.FromMinutes(4.5));
        rig.Plugin.Wake();

        await rig.Signal.UntilAsync(
            () => rig.Sink.CanonicalStateChanges.Any(change => change.State is FanDevice { Percent: 100 }), "the hood without another wake");
    }

    [Fact]
    public async Task The_reading_follows_the_last_command_of_a_burst_and_undoes_nothing()
    {
        await using var rig = new Rig("hood") { ConfirmationDelay = Confirmation };
        rig.Cloud.PublishesReports = false;
        await rig.StartAsync();
        rig.Appliance.IgnoresCommands = true;
        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 40));
        rig.Clock.Advance(TimeSpan.FromMinutes(4));
        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));
        var reads = rig.CallsTo("/state");

        await rig.StepAsync(TimeSpan.FromMinutes(4));
        rig.CallsTo("/state").Should().Be(reads);
        await rig.SendAsync(DeviceType.Light, ":lamp", DeviceCommandValue.Toggle("light.isOn", false));
        rig.Cloud.Controls()[^1].ToJsonString().Should().Be("""{"ventilation":{"fanSpeed":5},"lamp":{"lampBrightness":0}}""");

        rig.Appliance.State["ventilation"]!["fanSpeed"] = 5;
        await rig.PassAsync(TimeSpan.FromMinutes(6), () => rig.State<FanDevice>().Percent == 100, "the fan as the appliance has set it");
    }

    [Fact]
    public async Task A_refresh_right_after_a_command_waits_until_the_appliance_has_settled()
    {
        await using var rig = new Rig("hood") { ConfirmationDelay = Confirmation };
        rig.Cloud.PublishesReports = false;
        await rig.StartAsync();
        await rig.StepAsync(TimeSpan.FromMinutes(58));
        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));
        var reads = rig.CallsTo("/state");

        await rig.StepAsync(TimeSpan.FromMinutes(3));
        rig.CallsTo("/state").Should().Be(reads);
        await rig.PassAsync(TimeSpan.FromMinutes(3), () => rig.State<FanDevice>().Percent == 100, "the reading after the command");
        rig.CallsTo("/state").Should().Be(reads + 1);
    }

    [Fact]
    public async Task A_pushed_report_of_the_commanded_value_saves_the_reading()
    {
        await using var rig = new Rig("hood") { ConfirmationDelay = Confirmation };
        await rig.StartAsync();
        var reads = rig.CallsTo("/state");

        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));
        await rig.UntilStateAsync<FanDevice>(state => state.Percent == 100, "the pushed speed");
        await rig.StepAsync(TimeSpan.FromMinutes(6));

        rig.CallsTo("/state").Should().Be(reads);
    }

    [Fact]
    public async Task A_late_report_of_an_earlier_command_neither_saves_the_reading_nor_changes_what_the_next_command_sends()
    {
        await using var rig = new Rig("hood") { ConfirmationDelay = Confirmation };
        rig.Cloud.PublishesReports = false;
        await rig.StartAsync();
        var reads = rig.CallsTo("/state");
        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 40));
        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));

        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse("""{"ventilation":{"fanSpeed":2}}""")!);
        await rig.UntilStateAsync<FanDevice>(state => state.Percent == 40, "the late report");
        await rig.SendAsync(DeviceType.Light, ":lamp", DeviceCommandValue.Toggle("light.isOn", false));

        rig.Cloud.Controls()[^1]["ventilation"]!["fanSpeed"]!.ToJsonString().Should().Be("5");
        await rig.PassAsync(TimeSpan.FromMinutes(6), () => rig.CallsTo("/state") == reads + 1, "the reading");
    }

    private static Task SendAsync(Rig rig, SimulatedAppliance hood, double percent) => rig.Plugin.SendDeviceCommandAsync(
        $"lg-thinq:{hood.Id}", DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", percent)), CancellationToken.None);

    [Fact]
    public async Task A_refused_command_publishes_nothing_of_its_own()
    {
        await using var rig = await Rig.StartedAsync("hood");
        rig.Cloud.ErrorFor = call => call.Method == "POST" ? "2208" : call.Path.EndsWith("/state", StringComparison.Ordinal) ? "2000" : null;
        var published = rig.Sink.CanonicalStateChanges.Count;

        var command = () => rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));

        await command.Should().ThrowAsync<InvalidOperationException>().WithMessage("*was not carried out*");
        await rig.StepAsync(TimeSpan.Zero);
        rig.Sink.CanonicalStateChanges.Should().HaveCount(published);
    }

    [Fact]
    public async Task Power_on_answered_with_not_in_this_state_is_not_reported_as_done()
    {
        await using var rig = await Rig.StartedAsync("washer");
        rig.Cloud.ErrorFor = call => call.Method == "POST" ? "2302" : null;

        var on = () => rig.SendAsync(DeviceType.Appliance, DeviceCommandValue.Toggle("appliance.isOn", true));

        await on.Should().ThrowAsync<TimeoutException>().WithMessage("*2302*not known whether*");
        rig.State<ApplianceDevice>().IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task A_command_for_an_appliance_lg_has_lost_marks_it_offline()
    {
        await using var rig = await Rig.StartedAsync("washer");
        rig.Appliance.Connected = false;
        var published = rig.Sink.CanonicalStateChanges.Count;

        var start = () => rig.SendAsync(DeviceType.Appliance, DeviceCommandValue.Enum("appliance.command", "start"));

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*1222*was not carried out*");
        rig.Sink.AvailabilityChanges.Should().ContainSingle().Which.Online.Should().BeFalse();
        rig.Sink.CanonicalStateChanges.Should().HaveCount(published);
    }

    [Theory]
    [InlineData("2210")]
    [InlineData("2214")]
    public async Task An_error_the_plugin_does_not_know_claims_no_outcome(string code)
    {
        await using var rig = await Rig.StartedAsync("washer");
        rig.Cloud.ErrorFor = call => call.Method == "POST" ? code : null;

        var start = () => rig.SendAsync(DeviceType.Appliance, DeviceCommandValue.Enum("appliance.command", "start"));

        await start.Should().ThrowAsync<TimeoutException>().WithMessage($"*{code}*not known whether*");
    }

    [Fact]
    public async Task A_command_refused_for_the_account_shows_in_the_health_and_stops_the_next_one()
    {
        await using var rig = await Rig.StartedAsync("hood");
        rig.Cloud.ErrorFor = call => call.Method == "POST" ? "1306" : null;
        var command = () => rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 100));

        await command.Should().ThrowAsync<InvalidOperationException>().WithMessage("*1306*");
        rig.Health.Should().BeEquivalentTo(new { Status = PluginHealthStatus.Degraded });
        await rig.StepAsync(TimeSpan.Zero);
        await rig.StepAsync(TimeSpan.Zero);
        rig.Health.Message.Should().Contain("1306");
        var calls = rig.Cloud.Calls().Count;

        await command.Should().ThrowAsync<InvalidOperationException>().WithMessage("*1306*was not sent*");
        rig.Cloud.Calls().Should().HaveCount(calls);

        rig.Cloud.ErrorFor = _ => null;
        await rig.PassAsync(TimeSpan.FromMinutes(61), () => rig.Health.Status == PluginHealthStatus.Healthy, "the account again");
        await command.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_value_the_profile_excepts_is_refused_and_a_hood_uses_the_nearest_other_speed()
    {
        await using var rig = new Rig("dehumidifier", "hood");
        rig.Appliance.Profile["property"]!["humidity"]!["targetHumidity"]!["value"]!["w"]!["except"] = new JsonArray(50);
        rig.Cloud.Appliances[1].Profile["property"]!["ventilation"]!["fanSpeed"]!["value"]!["w"]!["except"] = new JsonArray(1, 3);
        await rig.StartAsync();

        var excepted = () => rig.SendAsync(DeviceType.Humidifier, DeviceCommandValue.Number("humidifier.targetHumidity", 50));
        await excepted.Should().ThrowAsync<NotSupportedException>().WithMessage("*except 50*");

        await rig.Plugin.SendDeviceCommandAsync($"lg-thinq:{rig.Cloud.Appliances[1].Id}",
            DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 60)), CancellationToken.None);
        rig.Cloud.Controls().Single()["ventilation"]!["fanSpeed"]!.ToJsonString().Should().Be("4");
    }

    [Fact]
    public async Task Separate_heating_and_cooling_temperatures_are_neither_shown_nor_set()
    {
        await using var rig = new Rig("air_conditioner");
        rig.Appliance.State["twoSetTemperature"] = new JsonObject { ["twoSetEnabled"] = true };
        await rig.StartAsync();

        rig.State<ClimateDevice>().TargetTemperature.Should().BeNull();
        rig.Described<DiscoveredClimateDevice>().TargetTemperature!.IsControllable.Should().BeFalse();
        var warmer = () => rig.SendAsync(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 22));
        await warmer.Should().ThrowAsync<NotSupportedException>().WithMessage("*separate heating and cooling*");
    }

    [Fact]
    public async Task The_temperature_range_follows_the_mode()
    {
        await using var rig = new Rig("air_conditioner");
        var celsius = rig.Appliance.Profile["property"]!["temperatureInUnits"]![0]!;
        celsius["heatTargetTemperature"] = JsonNode.Parse("""{"type":"range","mode":["w"],"value":{"w":{"max":28,"min":16,"step":1}}}""");
        foreach (var mode in new[] { "r", "w" })
        {
            rig.Appliance.Profile["property"]!["airConJobMode"]!["currentJobMode"]!["value"]![mode]!.AsArray().Add("HEAT");
        }

        await rig.StartAsync();
        rig.Described<DiscoveredClimateDevice>().TargetTemperature!.MinValue.Should().Be(18);

        await rig.SendAsync(DeviceType.Climate,
            DeviceCommandValue.Enum("climate.mode", "heat"), DeviceCommandValue.Number("climate.targetTemperature", 16));

        rig.Cloud.Controls()[^1]["temperatureInUnits"]!["heatTargetTemperature"]!.ToJsonString().Should().Be("16");
        await rig.Signal.UntilAsync(() => rig.Described<DiscoveredClimateDevice>().TargetTemperature is { MinValue: 16, MaxValue: 28 }, "the heating range");
    }
}
