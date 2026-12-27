using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Meross.Tests;

public sealed class HubTests
{
    private const string Sensor = Rig.Root + ":120027d21c19";
    private const string Valve = Rig.Root + ":01008c11";
    private const string Door = Rig.Root + ":160020100486";
    private const string Smoke = Rig.Root + ":28004811b776";

    [Fact]
    public async Task A_hub_reports_itself_and_each_subdevice()
    {
        await using var rig = await Rig.StartedAsync("msh300");

        rig.Sink.Discovered.Select(device => device.SourceId)
            .Should().BeEquivalentTo(Rig.Root, Sensor, Valve, Rig.Root + ":0100783a");

        var hub = rig.State<CoordinatorDevice>();
        hub.FirmwareVersion.Should().Be("4.1.26");
        hub.PairedDeviceCount.Should().Be(3);
    }

    [Fact]
    public async Task A_temperature_and_humidity_sensor_reports_its_recorded_readings()
    {
        await using var rig = await Rig.StartedAsync("msh300");

        var state = rig.State<SensorDevice>(Sensor);
        state.Temperature.Should().Be(15.2);
        state.Humidity.Should().Be(71);
        state.BatteryLevel.Should().Be(50);
        state.Online.Should().BeTrue();
    }

    [Fact]
    public async Task A_radiator_valve_reports_its_recorded_state()
    {
        await using var rig = await Rig.StartedAsync("msh300");

        var state = rig.State<ClimateDevice>(Valve);
        state.Mode.Should().Be(ClimateModeTokens.Heat);
        state.RunningState.Should().Be(ClimateRunningStateTokens.Heat);
        state.CurrentTemperature.Should().Be(15.5);
        state.TargetTemperature.Should().Be(27);
        state.Preset.Should().Be(ClimatePresetTokens.Comfort);
        state.SetpointMin.Should().Be(5);
        state.SetpointMax.Should().Be(35);
        state.BatteryLevel.Should().Be(100);
    }

    [Fact]
    public async Task A_target_temperature_puts_only_the_addressed_valve_in_manual_mode()
    {
        await using var rig = await Rig.StartedAsync("msh300");

        await rig.SendAsync(DeviceCommandValue.Number("climate.targetTemperature", 19.5), DeviceType.Climate, Valve);

        rig.Device.Sets.Select(set => set.Namespace)
            .Should().Equal("Appliance.Hub.Mts100.Mode", "Appliance.Hub.Mts100.Temperature");
        var state = rig.State<ClimateDevice>(Valve);
        state.TargetTemperature.Should().Be(19.5);
        state.Preset.Should().Be(ClimatePresetTokens.Manual);
        rig.State<ClimateDevice>(Rig.Root + ":0100783a").TargetTemperature.Should().Be(27);
    }

    [Fact]
    public async Task Turning_a_valve_off_uses_the_hub_toggle()
    {
        await using var rig = await Rig.StartedAsync("msh300");

        await rig.SendAsync(DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.SystemOff), DeviceType.Climate, Valve);

        rig.Device.Sets.Should().ContainSingle().Which.Namespace.Should().Be("Appliance.Hub.ToggleX");
        var state = rig.State<ClimateDevice>(Valve);
        state.Mode.Should().Be(ClimateModeTokens.SystemOff);
        state.RunningState.Should().Be(ClimateRunningStateTokens.Idle);
    }

    [Fact]
    public async Task A_door_sensor_and_a_smoke_alarm_report_their_recorded_state()
    {
        await using var rig = await Rig.StartedAsync("msh300hk");

        rig.State<SensorDevice>(Door).ContactOpen.Should().BeTrue();
        rig.State<SensorDevice>(Door).BatteryLevel.Should().Be(100);

        var smoke = rig.State<SmokeCoDetectorDevice>(Smoke);
        smoke.SmokeDetected.Should().BeFalse();
        smoke.AlarmState.Should().Be(AlarmStateTokens.Normal);
        smoke.FaultDetected.Should().BeFalse();
    }

    [Theory]
    [InlineData(25, true, AlarmStateTokens.Critical, false, false)]
    [InlineData(27, true, AlarmStateTokens.Critical, false, true)]
    [InlineData(24, false, AlarmStateTokens.Critical, false, false)]
    [InlineData(19, false, AlarmStateTokens.Warning, true, false)]
    public async Task A_smoke_alarm_status_becomes_an_alarm_state(int status, bool smoke, string alarmState, bool fault, bool muted)
    {
        await using var rig = await Rig.StartedAsync("msh300hk");

        rig.Device.Change((_, replies) => replies["Appliance.Hub.Sensor.All"]["all"]![1]!["smokeAlarm"]!["status"] = status);
        await rig.Eventually(() => rig.State<SmokeCoDetectorDevice>(Smoke).AlarmState == alarmState, "the alarm state changes");

        var state = rig.State<SmokeCoDetectorDevice>(Smoke);
        state.SmokeDetected.Should().Be(smoke);
        state.FaultDetected.Should().Be(fault);
        state.Muted.Should().Be(muted);
    }

    [Fact]
    public async Task A_smoke_alarm_status_the_plugin_does_not_know_is_reported_as_absent()
    {
        await using var rig = await Rig.StartedAsync("msh300hk");

        rig.Device.Change((_, replies) => replies["Appliance.Hub.Sensor.All"]["all"]![1]!["smokeAlarm"]!["status"] = 99);
        await rig.Eventually(() => rig.State<SmokeCoDetectorDevice>(Smoke).AlarmState is null, "the unknown status is published");

        rig.State<SmokeCoDetectorDevice>(Smoke).SmokeDetected.Should().BeNull();
    }

    [Fact]
    public async Task A_subdevice_the_hub_lost_contact_with_is_offline()
    {
        await using var rig = await Rig.StartedAsync("msh300");

        rig.Device.Change((state, _) => state["hub"]!["subdevice"]![0]!["status"] = 2);

        await rig.Eventually(() => !rig.State<SensorDevice>(Sensor).Online, "the sensor goes offline");
        rig.State<CoordinatorDevice>().Online.Should().BeTrue();
    }

    [Fact]
    public async Task A_subdevice_removed_from_the_hub_is_removed()
    {
        await using var rig = await Rig.StartedAsync("msh300");

        rig.Device.Change((state, _) => state["hub"]!["subdevice"]!.AsArray().RemoveAt(0));

        await rig.Eventually(() => rig.Sink.Removed.Contains(Sensor), "the sensor is removed");
        rig.State<CoordinatorDevice>().PairedDeviceCount.Should().Be(2);
    }

    [Fact]
    public async Task Subdevices_are_asked_for_in_groups_the_hub_can_answer()
    {
        var rig = new Rig("msh300");
        await using var _ = rig;
        rig.Device.Change((state, replies) =>
        {
            var subdevices = state["hub"]!["subdevice"]!.AsArray();
            var valves = replies["Appliance.Hub.Mts100.All"]["all"]!.AsArray();
            for (var i = 0; i < 5; i++)
            {
                var subdevice = subdevices[1]!.DeepClone();
                subdevice["id"] = $"0100AA0{i}";
                subdevices.Add(subdevice);
                var valve = valves[0]!.DeepClone();
                valve["id"] = $"0100AA0{i}";
                valves.Add(valve);
            }
        });

        await rig.StartAsync();

        rig.Device.Requests.Where(r => r.Namespace == "Appliance.Hub.Mts100.All")
            .Select(r => r.Payload["all"]!.AsArray().Count).Should().OnlyContain(count => count <= 4);
    }
}
