using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Tests;

public sealed class ApplianceStateTests
{
    private const string OperationState = "BSH.Common.Status.OperationState";
    private const string Remaining = "BSH.Common.Option.RemainingProgramTime";

    [Fact]
    public async Task A_counting_remaining_time_goes_down_between_two_reports()
    {
        await using var rig = await Rig.StartAsync(["Dishwasher"]);
        await rig.Simulator.SendAsync("Dishwasher", "STATUS", (OperationState, "BSH.Common.EnumType.OperationState.Run"));
        var started = await rig.ApplianceAfterAsync(
            "Dishwasher", "NOTIFY", (Remaining, 8800), ($"{Remaining}.AutoCountingDeltaPerSecond", -1));
        started.RemainingTime.Should().Be(8800);

        rig.Clock.Advance(TimeSpan.FromSeconds(60));
        await rig.Simulator.SendRawAsync("event: KEEP-ALIVE\ndata: \n\n");

        await Awaiting.Eventually(
            () => rig.Latest<ApplianceDevice>(rig.Id("Dishwasher"))!.RemainingTime == 8740, "the countdown to be published");
    }

    [Fact]
    public async Task A_missing_salt_that_blocks_the_program_is_an_error_until_it_is_refilled()
    {
        const string salt = "Dishcare.Dishwasher.Event.ProgramBlockedSaltLack";
        await using var rig = await Rig.StartAsync(["Dishwasher"]);

        var blocked = await rig.ApplianceAfterAsync("Dishwasher", "EVENT", (salt, "BSH.Common.EnumType.EventPresentState.Present"));
        var refilled = await rig.ApplianceAfterAsync("Dishwasher", "EVENT", (salt, "BSH.Common.EnumType.EventPresentState.Off"));

        blocked.Error.Should().Contain("salt");
        blocked.Property(salt).Should().Be("present");
        refilled.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_fridge_set_to_Fahrenheit_is_shown_and_set_in_Celsius()
    {
        const string key = "Refrigeration.FridgeFreezer.Setting.SetpointTemperatureRefrigerator";
        await using var rig = await Rig.StartAsync(["FridgeFreezer"], rig =>
        {
            var setting = rig.Simulator.Setting("FridgeFreezer", key)!;
            (setting["value"], setting["unit"]) = (41, "°F");
            setting["constraints"] = new JsonObject { ["min"] = 35, ["max"] = 46, ["access"] = "readWrite" };
        });
        var id = rig.Id("FridgeFreezer");

        rig.Latest<ApplianceDevice>(id)!.Channels!.Single().TargetTemperature.Should().Be(5);
        await rig.SendAsync(id, DeviceType.Appliance, DeviceCommandValue.Number("appliance.channels[1].targetTemperature", 4));

        rig.Simulator.Writes.Should().ContainSingle().Which.Body.Should().Contain("\"value\":39");
    }

    [Fact]
    public async Task The_oven_cavity_asks_for_the_unit_the_status_list_leaves_out()
    {
        const string cavity = "Cooking.Oven.Status.CurrentCavityTemperature";
        await using var rig = await Rig.StartAsync(["Oven"], rig => rig.Simulator.SetStatus("Oven", cavity, 180, "°C"));

        rig.Latest<ApplianceDevice>(rig.Id("Oven"))!.Channels.Should().ContainSingle()
            .Which.CurrentTemperature.Should().Be(180);
    }

    [Fact]
    public async Task A_custom_ambient_colour_is_shown_with_its_own_brightness()
    {
        await using var rig = await Rig.StartAsync(["Dishwasher"]);
        var id = $"{rig.Id("Dishwasher")}:light:ambient";

        await rig.Simulator.SendAsync("Dishwasher", "NOTIFY",
            ("BSH.Common.Setting.AmbientLightColor", "BSH.Common.EnumType.AmbientLightColor.CustomColor"),
            ("BSH.Common.Setting.AmbientLightCustomColor", "#800040"));

        var light = await Awaiting.Eventually(
            () => rig.Latest<LightDevice>(id) is { Color: not null } lit ? lit : null, "the colour");
        (light.Color!.Red, light.Color.Green, light.Color.Blue, light.Brightness).Should().Be((0x80, 0, 0x40, 50));
    }

    [Fact]
    public async Task An_unknown_operation_state_is_no_state_rather_than_the_nearest_one()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);

        var state = await rig.ApplianceAfterAsync("Washer", "STATUS", (OperationState, "BSH.Common.EnumType.OperationState.ActionRequired"));

        state.OperationalState.Should().BeNull();
        state.Property(OperationState).Should().Be("action_required");
    }

    [Fact]
    public async Task An_air_conditioner_is_a_thermostat_with_the_range_of_its_program()
    {
        const string cool = "HeatingVentilationAirConditioning.AirConditioner.Program.Cool";
        const string setpoint = "HeatingVentilationAirConditioning.AirConditioner.Option.SetpointTemperature";
        await using var rig = await Rig.StartAsync(["AirConditioner"], rig =>
        {
            rig.Simulator.SetPrograms("AirConditioner", null, cool, (setpoint, 24));
            rig.Simulator.ProgramDetails[cool] = JsonNode.Parse($$$"""
                {"key":"{{{cool}}}","options":[{"key":"{{{setpoint}}}","type":"Double","unit":"°C",
                 "constraints":{"min":17,"max":30,"stepsize":1,"default":25}}]}
                """)!.AsObject();
        });
        var id = rig.Id("AirConditioner");

        rig.Latest<ClimateDevice>(id).Should().Match<ClimateDevice>(air => air.Mode == "cool" && air.TargetTemperature == 24);
        rig.Declared<DiscoveredClimateDevice>(id).TargetTemperature.Should().Match<DiscoveredNumericFeature>(target =>
            target.MinValue == 17 && target.MaxValue == 30 && target.Step == 1);

        await rig.SendAsync(id, DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 21));
        await rig.SendAsync(id, DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", "system_off"));

        rig.Simulator.Writes.Select(write => write.Path[(write.Path.IndexOf(id, StringComparison.Ordinal) + id.Length)..]).Should().Equal(
            $"/programs/active/options/{setpoint}", "/settings/BSH.Common.Setting.PowerState");
        await Awaiting.Eventually(() => rig.Latest<ClimateDevice>(id)!.Mode == "system_off", "the thermostat to be off");
    }
}
