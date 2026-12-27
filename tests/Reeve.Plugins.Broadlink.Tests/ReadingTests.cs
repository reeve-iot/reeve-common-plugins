using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Broadlink.Canonical;
using Reeve.Plugins.Broadlink.Simulator;

namespace Reeve.Plugins.Broadlink.Tests;

public sealed class ReadingTests
{
    [Theory]
    [InlineData("sp2", true)]
    [InlineData("sp3", false)]
    [InlineData("sp4", true)]
    public async Task A_plain_plug_reports_one_socket_and_no_measurements(string kind, bool on)
    {
        await using var rig = await (await Rig.StartAsync(kind)).ConnectedAsync();

        var outlet = rig.LastState.Should().BeOfType<OutletDevice>().Subject;
        outlet.Channels.Should().ContainSingle().Which.Should().BeEquivalentTo(new OutletChannel(1, on, null, "Socket"));
        outlet.Power.Should().BeNull();
        var descriptor = rig.LastDescriptor.Should().BeOfType<DiscoveredOutletDevice>().Subject;
        descriptor.PowerWatts.Should().BeNull();
        descriptor.Channels.Should().ContainSingle().Which.IsControllable.Should().BeTrue();
    }

    [Theory]
    [InlineData("sp2s", 42.5)]
    [InlineData("sp3s", 123.45)]
    public async Task A_metering_plug_reports_its_power_in_watts(string kind, double watts)
    {
        await using var rig = await (await Rig.StartAsync(kind)).ConnectedAsync();

        var outlet = rig.LastState.Should().BeOfType<OutletDevice>().Subject;
        outlet.Channels.Single().IsOn.Should().BeTrue();
        outlet.Power!.Power.Should().BeApproximately(watts, 1e-9);
        outlet.Power.Energy.Should().BeNull();
        rig.LastDescriptor.Should().BeOfType<DiscoveredOutletDevice>().Which.PowerWatts.Should().NotBeNull();
    }

    [Fact]
    public async Task An_sp4b_reports_power_voltage_current_energy_and_overload()
    {
        await using var rig = await (await Rig.StartAsync("sp4b")).ConnectedAsync();

        var outlet = rig.LastState.Should().BeOfType<OutletDevice>().Subject;
        outlet.Channels.Single().IsOn.Should().BeFalse();
        outlet.Power.Should().BeEquivalentTo(new PowerSpec(283.93, 12340, 230.1, 1.234), o => o
            .Using<double>(c => c.Subject.Should().BeApproximately(c.Expectation, 1e-6)).WhenTypeIs<double>());
        outlet.UnmappedProperties.Should().ContainSingle(p => p.Key == BroadlinkKeys.Overload).Which.CurrentValue.Should().Be("16");
    }

    [Fact]
    public async Task An_sp4b_that_reports_no_meter_declares_none()
    {
        await using var rig = await (await Rig.StartAsync("sp4b", simulated =>
        {
            var state = ((JsonPlugBehaviour)simulated.Behaviour).State;
            foreach (var key in new[] { "current", "volt", "power", "totalconsum", "overload" })
            {
                state[key] = -1;
            }
        })).ConnectedAsync();

        rig.LastState.Should().BeOfType<OutletDevice>().Which.Power.Should().BeNull();
        var descriptor = rig.LastDescriptor.Should().BeOfType<DiscoveredOutletDevice>().Subject;
        descriptor.PowerWatts.Should().BeNull();
        descriptor.EnergyKWh.Should().BeNull();
        descriptor.UnmappedProperties.Should().BeNull();
    }

    [Fact]
    public async Task An_mp1_reports_four_sockets()
    {
        await using var rig = await (await Rig.StartAsync("mp1")).ConnectedAsync();

        rig.LastState.Should().BeOfType<OutletDevice>().Which.Channels.Select(c => (c.Index, c.IsOn))
            .Should().Equal((1, true), (2, false), (3, true), (4, false));
    }

    [Fact]
    public async Task An_mp1s_reports_four_sockets_and_its_meter()
    {
        await using var rig = await (await Rig.StartAsync("mp1s")).ConnectedAsync();

        var outlet = rig.LastState.Should().BeOfType<OutletDevice>().Subject;
        outlet.Channels.Select(c => c.IsOn).Should().Equal(false, true, false, true);
        outlet.Power!.Voltage.Should().BeApproximately(230.5, 1e-6);
        outlet.Power.Current.Should().BeApproximately(1.2345, 1e-6);
        outlet.Power.Power.Should().BeApproximately(283.45, 1e-6);
        outlet.Power.Energy.Should().BeApproximately(1234560, 1e-3);
    }

    [Fact]
    public async Task A_bg1_reports_two_sockets()
    {
        await using var rig = await (await Rig.StartAsync("bg1")).ConnectedAsync();

        rig.LastState.Should().BeOfType<OutletDevice>().Which.Channels.Select(c => c.IsOn).Should().Equal(true, false);
    }

    [Fact]
    public async Task An_a1_reports_temperature_humidity_and_named_levels()
    {
        await using var rig = await (await Rig.StartAsync("a1")).ConnectedAsync();

        var sensor = rig.LastState.Should().BeOfType<SensorDevice>().Subject;
        sensor.Temperature.Should().BeApproximately(21.4, 1e-9);
        sensor.Humidity.Should().BeApproximately(48.7, 1e-9);
        sensor.UnmappedProperties!.ToDictionary(p => p.Key, p => p.CurrentValue).Should().Equal(new Dictionary<string, string?>
        {
            [BroadlinkKeys.Light] = "normal",
            [BroadlinkKeys.AirQuality] = "good",
            [BroadlinkKeys.Noise] = "quiet",
        });
    }

    [Fact]
    public async Task An_a1_level_outside_the_known_range_reads_as_absent()
    {
        await using var rig = await (await Rig.StartAsync("a1", s => ((ClimateSensorBehaviour)s.Behaviour).Noise = 9))
            .ConnectedAsync();

        rig.LastState.UnmappedProperties!.Single(p => p.Key == BroadlinkKeys.Noise).CurrentValue.Should().BeNull();
    }

    [Fact]
    public async Task An_a2_reports_temperature_humidity_and_particles()
    {
        await using var rig = await (await Rig.StartAsync("a2")).ConnectedAsync();

        var sensor = rig.LastState.Should().BeOfType<SensorDevice>().Subject;
        (sensor.Temperature, sensor.Humidity, sensor.Pm10, sensor.Pm25, sensor.Pm1).Should().Be((22, 51, 14, 9, 6));
    }

    [Theory]
    [InlineData("rmmini")]
    [InlineData("rmminib")]
    [InlineData("rm5plus")]
    public async Task A_remote_without_sensors_reports_only_its_send_properties(string kind)
    {
        await using var rig = await (await Rig.StartAsync(kind)).ConnectedAsync();

        var sensor = rig.LastState.Should().BeOfType<SensorDevice>().Subject;
        sensor.Temperature.Should().BeNull();
        sensor.Humidity.Should().BeNull();
        sensor.UnmappedProperties!.Where(p => p.Writable).Select(p => p.Key)
            .Should().BeEquivalentTo(BroadlinkKeys.SendCommand, BroadlinkKeys.SendCode);
        var descriptor = rig.LastDescriptor.Should().BeOfType<DiscoveredSensorDevice>().Subject;
        descriptor.Temperature.Should().BeNull();
    }

    [Fact]
    public async Task An_rm_pro_reports_its_temperature()
    {
        await using var rig = await (await Rig.StartAsync("rmpro")).ConnectedAsync();

        var sensor = rig.LastState.Should().BeOfType<SensorDevice>().Subject;
        sensor.Temperature.Should().BeApproximately(23.4, 1e-9);
        sensor.Humidity.Should().BeNull();
    }

    [Fact]
    public async Task An_rm4_pro_reports_temperature_and_humidity()
    {
        await using var rig = await (await Rig.StartAsync("rm4pro")).ConnectedAsync();

        var sensor = rig.LastState.Should().BeOfType<SensorDevice>().Subject;
        sensor.Temperature.Should().BeApproximately(24.56, 1e-9);
        sensor.Humidity.Should().BeApproximately(45.67, 1e-9);
    }

    [Fact]
    public async Task An_rm4_without_its_sensor_cable_declares_no_sensor_until_one_reports()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();

        rig.LastDescriptor.Should().BeOfType<DiscoveredSensorDevice>().Which.Temperature.Should().BeNull();
        rig.LastState.Should().BeOfType<SensorDevice>().Which.Temperature.Should().BeNull();

        var remote = rig.Behaviour<RemoteBehaviour>();
        remote.Temperature = 19.25;
        remote.Humidity = 40.5;
        await Wait.Until(() => rig.LastState is SensorDevice { Temperature: not null }, "the sensor cable reports");

        rig.LastDescriptor.Should().BeOfType<DiscoveredSensorDevice>().Which.Humidity.Should().NotBeNull();
        var sensor = (SensorDevice)rig.LastState;
        sensor.Temperature.Should().BeApproximately(19.25, 1e-9);
        sensor.Humidity.Should().BeApproximately(40.5, 1e-9);
    }

    [Fact]
    public async Task An_rm_pro_that_starts_with_the_minus_seven_glitch_reports_no_temperature()
    {
        await using var rig = await (await Rig.StartAsync("rmpro", s => ((RemoteBehaviour)s.Behaviour).Temperature = -7))
            .ConnectedAsync();

        rig.LastState.Should().BeOfType<SensorDevice>().Which.Temperature.Should().BeNull();
    }

    [Fact]
    public async Task An_rm_pro_keeps_its_last_temperature_through_the_minus_seven_glitch()
    {
        await using var rig = await (await Rig.StartAsync("rmpro")).ConnectedAsync();

        rig.Behaviour<RemoteBehaviour>().Temperature = -7;
        await rig.NextStateAsync();
        await rig.NextStateAsync();

        rig.LastState.Should().BeOfType<SensorDevice>().Which.Temperature.Should().BeApproximately(23.4, 1e-9);
    }

    [Fact]
    public async Task The_device_is_named_after_itself_and_identified_by_its_mac()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();

        rig.LastDescriptor.SourceId.Should().Be("broadlink-34ea34000001");
        rig.LastDescriptor.FriendlyName.Should().Be("Sim sp2");
        rig.Events.AvailabilityChanges.Last().Should().Be(new Reeve.PluginAuthoring.TestKit.DeviceAvailabilityChange(rig.SourceId, true));
        await Wait.Until(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the plugin is healthy");
    }

    [Fact]
    public async Task An_rm4_whose_sensor_cable_is_unplugged_reads_as_absent_instead_of_zero()
    {
        await using var rig = await (await Rig.StartAsync("rm4pro")).ConnectedAsync();
        var remote = rig.Behaviour<RemoteBehaviour>();

        remote.Temperature = 0;
        await Wait.Until(() => rig.LastState is SensorDevice { Temperature: 0 }, "freezing point is a reading");
        remote.Humidity = 0;
        await Wait.Until(() => rig.LastState is SensorDevice { Humidity: null }, "the unplugged cable is noticed");

        rig.LastState.Should().BeOfType<SensorDevice>().Which.Temperature.Should().BeNull();
    }

    [Fact]
    public async Task A_resync_announces_the_device_again_without_waiting_for_the_next_poll()
    {
        await using var rig = await (await Rig.StartAsync(
            "sp2", configure: plugin => plugin.PollIntervalOverride = TimeSpan.FromHours(1))).ConnectedAsync();

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        rig.Events.Discovered.Should().HaveCount(2);
        rig.Events.CanonicalStateChanges.Should().HaveCount(2);
    }
}
