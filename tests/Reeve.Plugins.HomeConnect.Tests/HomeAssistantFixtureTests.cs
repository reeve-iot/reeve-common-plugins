using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Tests;

public sealed class HomeAssistantFixtureTests
{
    private const string Remaining = "BSH.Common.Option.RemainingProgramTime";
    private const string Progress = "BSH.Common.Option.ProgramProgress";
    private const string OperationState = "BSH.Common.Status.OperationState";
    private const string ActiveProgram = "BSH.Common.Root.ActiveProgram";
    private const string NextProgram = "Cooking.Oven.Program.HeatingMode.TopBottomHeating";

    private static string State(string name) => $"BSH.Common.EnumType.OperationState.{name}";

    [Fact]
    public async Task Every_appliance_of_the_fixtures_becomes_a_device_with_the_programs_Home_Assistant_offers()
    {
        await using var rig = await Rig.StartAsync([]);

        rig.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.Healthy && health.Message!.Contains($"{rig.Simulator.Appliances.Count} appliance(s), 0 offline"));
        Modes("Dishwasher").Should().Equal("auto_1", "auto_2", "auto_3", "eco_50", "quick_45");
        Modes("Washer").Should().Equal("cotton", "easy_care", "mix", "delicates_silk", "wool");
        Modes("Dryer").Should().Equal("cotton", "synthetic", "mix");
        Modes("Oven").Should().Equal("heating_mode_hot_air", "heating_mode_top_bottom_heating", "heating_mode_pizza_setting");
        Modes("CoffeeMaker").Should().Equal("beverage_espresso", "beverage_espresso_macchiato", "beverage_coffee",
            "beverage_cappuccino", "beverage_latte_macchiato", "beverage_caffe_latte");
        Modes("Hood").Should().Equal("hood_automatic", "hood_venting", "hood_delayed_shut_off");
        Modes("WasherDryer").Should().Equal("mix");
        foreach (var type in new[] { "FridgeFreezer", "Refrigerator", "Freezer", "Hob", "CookProcessor", "Microwave" })
        {
            rig.Declared<DiscoveredApplianceDevice>(rig.Id(type)).Mode.Should().BeNull();
        }

        rig.Declared<DiscoveredClimateDevice>(rig.Id("AirConditioner")).Mode!.AllowedValues
            .Should().BeEquivalentTo("auto", "cool", "dry", "fan_only", "heat", "system_off");

        IEnumerable<string> Modes(string type) => rig.Declared<DiscoveredApplianceDevice>(rig.Id(type)).Mode!.AllowedValues;
    }

    [Fact]
    public async Task The_fixture_settings_and_status_of_a_dishwasher_reach_its_state()
    {
        await using var rig = await Rig.StartAsync(["Dishwasher"]);
        var id = rig.Id("Dishwasher");

        var state = rig.Latest<ApplianceDevice>(id)!;
        state.Should().Match<ApplianceDevice>(dishwasher =>
            dishwasher.Online && dishwasher.IsOn == true && dishwasher.DeviceClass == "dishwasher"
            && dishwasher.OperationalState == "stopped" && dishwasher.Mode == "auto_1" && dishwasher.Error == null);
        state.Property("BSH.Common.Setting.ChildLock").Should().Be("false");
        state.Property("BSH.Common.Status.RemoteControlStartAllowed").Should().Be("true");
        state.Property(OperationState).Should().Be("ready");
        var declared = rig.Declared<DiscoveredApplianceDevice>(id);
        declared.IsOn!.IsControllable.Should().BeTrue();
        declared.Command!.AllowedValues.Should().BeEquivalentTo("start", "resume", "stop");

        rig.Latest<LightDevice>($"{id}:light:ambient").Should().Match<LightDevice>(light =>
            light.IsOn && light.Brightness == 70 && light.Color == null);
    }

    [Fact]
    public async Task The_fixture_fridge_shows_its_setpoint_its_light_and_its_door()
    {
        await using var rig = await Rig.StartAsync(["FridgeFreezer"], rig =>
            rig.Simulator.SettingDetails["Refrigeration.FridgeFreezer.Setting.SetpointTemperatureRefrigerator"] = new()
            {
                ["key"] = "Refrigeration.FridgeFreezer.Setting.SetpointTemperatureRefrigerator", ["value"] = 8, ["unit"] = "°C",
                ["type"] = "Double", ["constraints"] = new System.Text.Json.Nodes.JsonObject { ["min"] = 2, ["max"] = 8, ["access"] = "readWrite" },
            });
        var id = rig.Id("FridgeFreezer");

        rig.Latest<ApplianceDevice>(id)!.Channels.Should().ContainSingle().Which.Should().Match<ApplianceChannel>(channel =>
            channel.Index == 1 && channel.TargetTemperature == 8);
        rig.Declared<DiscoveredApplianceDevice>(id).Channels!.Single().Members.Should().ContainSingle()
            .Which.Should().Match<DiscoveredChannelMember>(member =>
                member.Member == "targetTemperature" && member.IsControllable && member.MinValue == 2 && member.MaxValue == 8);
        rig.Latest<LightDevice>($"{id}:light:external").Should().Match<LightDevice>(light => light.IsOn && light.Brightness == 70);
        rig.Latest<SensorDevice>($"{id}:door:refrigerator")!.ContactOpen.Should().BeTrue();
        rig.Latest<ApplianceDevice>(id)!.Property("BSH.Common.Status.DoorState").Should().BeNull(
            "the general door state of a cooling appliance does not follow its doors");
    }

    [Fact]
    public async Task A_delayed_dishwasher_run_shows_the_times_Home_Assistant_records()
    {
        await using var rig = await Rig.StartAsync(
            ["Dishwasher"], rig => rig.Simulator.SetStatus("Dishwasher", OperationState, State("DelayedStart")));

        (string State, string Kind, (string, object?)[] Values, string? Operational, int? Remaining, string? Progress)[] sequence =
        [
            ("DelayedStart", "delayed_start", [(Remaining, 30), (Progress, 12)], null, null, null),
            ("Run", "run", [(Remaining, 0), (Progress, 60)], "running", 0, "60"),
            ("Run", "run", [(Remaining, 0), (Progress, 80)], "running", 0, "80"),
            ("Run", "run", [(Remaining, 20), (Progress, 99)], "running", 20, "99"),
            ("Run", "run", [(Remaining, null), (Progress, 99)], "running", null, "99"),
            ("Ready", "ready", [], "stopped", null, null),
        ];
        foreach (var step in sequence)
        {
            await rig.Simulator.SendAsync("Dishwasher", "STATUS", (OperationState, State(step.State)));
            var state = await rig.ApplianceAfterAsync("Dishwasher", "EVENT", step.Values);

            state.Property(OperationState).Should().Be(step.Kind);
            state.OperationalState.Should().Be(step.Operational);
            state.RemainingTime.Should().Be(step.Remaining);
            state.Property(Progress).Should().Be(step.Progress);
        }
    }

    public static TheoryData<string[]> EndsOfARun =>
    [
        new[] { "program", "ready" },
        new[] { "ready", "program" },
        new[] { "ready" },
    ];

    [Theory]
    [MemberData(nameof(EndsOfARun))]
    public async Task A_program_without_a_timer_does_not_show_the_time_of_the_one_before(string[] end)
    {
        await using var rig = await RunningOvenAsync();
        var running = await rig.ApplianceAfterAsync("Oven", "NOTIFY", (Remaining, 1800), (Progress, 10));
        (running.RemainingTime, running.Property(Progress)).Should().Be((1800, "10"));

        foreach (var step in end)
        {
            await (step == "program"
                ? rig.Simulator.SendAsync("Oven", "NOTIFY", (ActiveProgram, null))
                : rig.Simulator.SendAsync("Oven", "STATUS", (OperationState, State("Ready"))));
        }

        await rig.Simulator.SendAsync("Oven", "NOTIFY", (ActiveProgram, NextProgram));
        var next = await rig.ApplianceAfterAsync("Oven", "STATUS", (OperationState, State("Run")));

        (next.RemainingTime, next.Property(Progress)).Should().Be((null, null));
        next.Mode.Should().Be("heating_mode_top_bottom_heating");
    }

    [Fact]
    public async Task A_program_change_with_a_new_timer_shows_the_new_time_in_any_order_of_the_items()
    {
        await using var rig = await RunningOvenAsync();
        await rig.ApplianceAfterAsync("Oven", "NOTIFY", (Remaining, 1800), (Progress, 10));

        var after = await rig.ApplianceAfterAsync("Oven", "NOTIFY", (Remaining, 600), (Progress, 0), (ActiveProgram, NextProgram));

        (after.RemainingTime, after.Property(Progress)).Should().Be((600, "0"));
    }

    [Fact]
    public async Task Pausing_and_resuming_keeps_the_remaining_time()
    {
        await using var rig = await RunningOvenAsync();
        await rig.ApplianceAfterAsync("Oven", "NOTIFY", (Remaining, 1800), (Progress, 10));

        var paused = await rig.ApplianceAfterAsync("Oven", "STATUS", (OperationState, State("Pause")));
        var resumed = await rig.ApplianceAfterAsync("Oven", "STATUS", (OperationState, State("Run")));

        (paused.OperationalState, paused.RemainingTime).Should().Be(("paused", 1800));
        (resumed.OperationalState, resumed.RemainingTime).Should().Be(("running", 1800));
    }

    private static Task<Rig> RunningOvenAsync()
        => Rig.StartAsync(["Oven"], rig => rig.Simulator.SetStatus("Oven", OperationState, State("Run")));
}
