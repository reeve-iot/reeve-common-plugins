using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Meross.Tests;

public sealed class ClimateTests
{
    [Fact]
    public async Task A_thermostat_that_is_off_reports_its_recorded_temperatures()
    {
        await using var rig = await Rig.StartedAsync("mts200");

        var described = rig.Described<DiscoveredClimateDevice>();
        described.TargetTemperature!.MinValue.Should().Be(5);
        described.TargetTemperature.MaxValue.Should().Be(35);
        described.Mode!.AllowedValues.Should().Equal(ClimateModeTokens.SystemOff, ClimateModeTokens.Heat);

        var state = rig.State<ClimateDevice>();
        state.Mode.Should().Be(ClimateModeTokens.SystemOff);
        state.RunningState.Should().Be(ClimateRunningStateTokens.Idle);
        state.CurrentTemperature.Should().Be(17.7);
        state.TargetTemperature.Should().Be(15.5);
        state.Preset.Should().Be(ClimatePresetTokens.Sleep);
        state.SetpointMin.Should().Be(5);
        state.SetpointMax.Should().Be(35);
    }

    [Fact]
    public async Task A_thermostat_in_manual_mode_reports_the_manual_preset()
    {
        await using var rig = await Rig.StartedAsync("mts200b");

        var state = rig.State<ClimateDevice>();
        state.Mode.Should().Be(ClimateModeTokens.Heat);
        state.Preset.Should().Be(ClimatePresetTokens.Manual);
        state.TargetTemperature.Should().Be(21);
    }

    [Fact]
    public async Task A_target_temperature_switches_the_thermostat_to_manual_in_one_message()
    {
        await using var rig = await Rig.StartedAsync("mts200");

        await rig.Plugin.SendDeviceCommandAsync(
            Rig.Root,
            new DeviceCommand(DeviceType.Climate,
            [
                DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Heat),
                DeviceCommandValue.Number("climate.targetTemperature", 22.5),
            ]),
            CancellationToken.None);

        var change = rig.Device.Sets.Should().ContainSingle().Subject.Payload["mode"]![0]!;
        change["onoff"]!.GetValue<int>().Should().Be(1);
        change["mode"]!.GetValue<int>().Should().Be(4);
        change["manualTemp"]!.GetValue<int>().Should().Be(225);

        var state = rig.State<ClimateDevice>();
        state.Mode.Should().Be(ClimateModeTokens.Heat);
        state.TargetTemperature.Should().Be(22.5);
        state.Preset.Should().Be(ClimatePresetTokens.Manual);
    }

    [Fact]
    public async Task A_preset_selects_the_temperature_the_thermostat_stores_for_it()
    {
        await using var rig = await Rig.StartedAsync("mts200");

        await rig.SendAsync(DeviceCommandValue.Enum("climate.preset", ClimatePresetTokens.Comfort), DeviceType.Climate);

        var state = rig.State<ClimateDevice>();
        state.Preset.Should().Be(ClimatePresetTokens.Comfort);
        state.TargetTemperature.Should().Be(20);
        state.Mode.Should().Be(ClimateModeTokens.Heat);
    }

    [Fact]
    public async Task A_thermostat_following_its_schedule_reports_no_preset()
    {
        var rig = new Rig("mts200");
        await using var _ = rig;
        rig.Device.Change((state, _) => state["thermostat"]!["mode"]![0]!["mode"] = 3);

        await rig.StartAsync();

        rig.State<ClimateDevice>().Preset.Should().BeNull();
    }

    [Fact]
    public async Task A_preset_the_thermostat_lacks_is_refused()
    {
        await using var rig = await Rig.StartedAsync("mts200");

        var act = () => rig.SendAsync(DeviceCommandValue.Enum("climate.preset", ClimatePresetTokens.Boost), DeviceType.Climate);

        await act.Should().ThrowAsync<NotSupportedException>();
        rig.Device.Sets.Should().BeEmpty();
    }

    [Theory]
    [InlineData(4.5)]
    [InlineData(35.5)]
    [InlineData(double.NaN)]
    public async Task A_target_temperature_outside_the_thermostats_range_is_refused(double celsius)
    {
        await using var rig = await Rig.StartedAsync("mts200");

        var act = () => rig.SendAsync(DeviceCommandValue.Number("climate.targetTemperature", celsius), DeviceType.Climate);

        await act.Should().ThrowAsync<NotSupportedException>();
        rig.Device.Sets.Should().BeEmpty();
    }

    [Fact]
    public async Task A_thermostat_that_does_not_say_whether_it_heats_reports_no_running_state()
    {
        var rig = new Rig("mts200b");
        await using var _ = rig;
        rig.Device.Change((state, _) => state["thermostat"]!["mode"]![0]!.AsObject().Remove("state"));

        await rig.StartAsync();

        rig.State<ClimateDevice>().RunningState.Should().BeNull();
    }

    [Fact]
    public async Task A_thermostat_in_summer_mode_cools()
    {
        var rig = new Rig("mts200b");
        await using var _ = rig;
        rig.Device.Change((state, _) =>
        {
            state["thermostat"]!["summerMode"] = SummerMode(2);
            state["thermostat"]!["mode"]![0]!["state"] = 1;
        });

        await rig.StartAsync();

        var described = rig.Described<DiscoveredClimateDevice>();
        described.Mode!.AllowedValues.Should().Equal(ClimateModeTokens.SystemOff, ClimateModeTokens.Cool);
        described.RunningState!.AllowedValues.Should().Equal(ClimateRunningStateTokens.Idle, ClimateRunningStateTokens.Cool);
        rig.State<ClimateDevice>().Mode.Should().Be(ClimateModeTokens.Cool);
        rig.State<ClimateDevice>().RunningState.Should().Be(ClimateRunningStateTokens.Cool);

        var heat = () => rig.SendAsync(DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Heat), DeviceType.Climate);
        await heat.Should().ThrowAsync<NotSupportedException>();
        rig.Device.Sets.Should().BeEmpty();

        await rig.SendAsync(DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Cool), DeviceType.Climate);
        rig.Device.Sets.Single().Payload["mode"]![0]!["onoff"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task A_thermostat_switched_to_summer_mode_offers_cooling_from_then_on()
    {
        await using var rig = await Rig.StartedAsync("mts200b");
        rig.State<ClimateDevice>().Mode.Should().Be(ClimateModeTokens.Heat);

        rig.Device.Change((state, _) => state["thermostat"]!["summerMode"] = SummerMode(2));

        await rig.Eventually(() => rig.State<ClimateDevice>().Mode == ClimateModeTokens.Cool, "the thermostat cools");
        rig.Described<DiscoveredClimateDevice>().Mode!.AllowedValues.Should().Contain(ClimateModeTokens.Cool);
    }

    private static System.Text.Json.Nodes.JsonArray SummerMode(int mode) =>
        [new System.Text.Json.Nodes.JsonObject { ["channel"] = 0, ["mode"] = mode }];

    [Fact]
    public async Task A_command_follows_the_mode_and_the_range_the_thermostat_has_now()
    {
        var rig = new Rig("mts200b", pollInterval: TimeSpan.FromHours(1));
        await using var _ = rig;
        rig.Device.Change((state, _) => state["thermostat"]!["summerMode"] = SummerMode(2));
        await rig.StartAsync();
        rig.Device.Change((state, _) =>
        {
            state["thermostat"]!["summerMode"] = SummerMode(1);
            state["thermostat"]!["mode"]![0]!["max"] = 250;
        });

        var cool = () => rig.SendAsync(DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Cool), DeviceType.Climate);
        await cool.Should().ThrowAsync<NotSupportedException>();
        rig.Device.Sets.Should().BeEmpty();

        await rig.Eventually(() => rig.Described<DiscoveredClimateDevice>().Mode!.AllowedValues.Contains(ClimateModeTokens.Heat), "the thermostat is announced again");
        var hot = () => rig.SendAsync(DeviceCommandValue.Number("climate.targetTemperature", 30), DeviceType.Climate);
        await hot.Should().ThrowAsync<NotSupportedException>();
        rig.Device.Sets.Should().BeEmpty();
    }
}
