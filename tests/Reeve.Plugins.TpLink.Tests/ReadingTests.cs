using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.TpLink.Simulator;

namespace Reeve.Plugins.TpLink.Tests;

public sealed class ReadingTests
{
    [Theory]
    [InlineData("hs100")]
    [InlineData("ep25-klap1")]
    [InlineData("ep25-klap2")]
    [InlineData("p100")]
    public async Task A_plug_reports_its_socket_over_every_protocol(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind);

        rig.Last<OutletDevice>().Channels.Should().ContainSingle().Which.IsOn.Should().BeFalse();
        rig.Device.Face.On = true;
        await Wait.Until(() => rig.Last<OutletDevice>().Channels[0].IsOn, "the plug shows on", rig.Describe);
        rig.Last<OutletDevice>().FriendlyName.Should().Be(rig.Device.Face.Name);
    }

    [Theory]
    [InlineData("p110-passthrough")]
    [InlineData("p100-passthrough2")]
    public async Task The_old_tapo_login_works_once_it_is_allowed(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind, config => config[TpLinkConfig.OldTapoLoginKey] = "true");

        rig.Last<OutletDevice>().Channels.Should().ContainSingle();
        rig.Device.Log.SignIns.Should().Be(1);
    }

    [Theory]
    [InlineData("hs110", 1_204d)]
    [InlineData("hs110-old", 1_204d)]
    [InlineData("ep25-klap2", 1_204d)]
    [InlineData("p110", 1_204d)]
    public async Task A_metering_plug_reports_power_in_canonical_units(string kind, double wattHours)
    {
        await using var rig = await Rig.ServingAsync(kind);

        var power = rig.Last<OutletDevice>().Power!;
        power.Power.Should().BeApproximately(12.345, 1e-9);
        power.Voltage.Should().BeApproximately(230.1, 1e-9);
        power.Current.Should().BeApproximately(0.054, 1e-9);
        power.Energy.Should().BeApproximately(wattHours, 1e-6);
        rig.Events.Discovered.OfType<DiscoveredOutletDevice>().Last().PowerWatts.Should().NotBeNull();
    }

    [Fact]
    public async Task A_plug_without_a_meter_declares_no_power()
    {
        await using var rig = await Rig.ServingAsync("p100");

        rig.Last<OutletDevice>().Power.Should().BeNull();
        rig.Events.Discovered.OfType<DiscoveredOutletDevice>().Last().PowerWatts.Should().BeNull();
    }

    [Fact]
    public async Task A_meter_without_voltage_leaves_voltage_absent()
    {
        await using var rig = await Rig.ServingAsync("p110-passthrough", config => config[TpLinkConfig.OldTapoLoginKey] = "true");

        rig.Last<OutletDevice>().Power.Should().Be(new PowerSpec(12.345, 1_204));
        rig.Events.Discovered.OfType<DiscoveredOutletDevice>().Last().VoltageVolts.Should().BeNull();
    }

    [Theory]
    [InlineData("hs300")]
    [InlineData("p304m")]
    public async Task A_metering_strip_reports_every_socket_and_their_sum(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind);

        var strip = rig.Last<OutletDevice>();
        strip.Channels.Select(channel => channel.Index).Should().Equal(1, 2, 3, 4, 5, 6);
        strip.Channels.Select(channel => channel.Label).Should().StartWith("Socket 1").And.EndWith("Socket 6");
        strip.Channels[2].Power!.Power.Should().BeApproximately(3, 1e-9);
        strip.Power!.Power.Should().BeApproximately(21, 1e-9);
        strip.Power.Energy.Should().BeApproximately(2_100, 1e-6);
        strip.Power.Voltage.Should().BeApproximately(229.8, 1e-9);
    }

    [Fact]
    public async Task A_strip_without_meters_reports_its_sockets()
    {
        await using var rig = await Rig.ServingAsync("p300");
        rig.Device.Face.Sockets[1].On = true;

        await Wait.Until(() => rig.Last<OutletDevice>().Channels[1].IsOn, "the second socket shows on", rig.Describe);
        rig.Last<OutletDevice>().Channels.Select(channel => channel.IsOn).Should().Equal(false, true, false);
        rig.Last<OutletDevice>().Power.Should().BeNull();
    }

    [Fact]
    public async Task A_wall_switch_is_a_switch()
    {
        await using var rig = await Rig.ServingAsync("hs200");

        rig.Last<SwitchDevice>().Channels.Should().ContainSingle();
    }

    [Theory]
    [InlineData("hs220")]
    [InlineData("s500d")]
    [InlineData("l510")]
    public async Task A_dimmer_is_a_light_with_brightness_only(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind);

        rig.Last<LightDevice>().Brightness.Should().Be(60);
        var described = rig.Events.Discovered.OfType<DiscoveredLightDevice>().Last();
        described.Brightness.Should().NotBeNull();
        described.Color.Should().BeNull();
        described.ColorTemperature.Should().BeNull();
    }

    [Theory]
    [InlineData("lb130", 2700, 9000)]
    [InlineData("l530", 4000, 6500)]
    public async Task A_colour_lamp_reports_either_white_or_colour(string kind, int kelvin, int maxKelvin)
    {
        await using var rig = await Rig.ServingAsync(kind);
        rig.Last<LightDevice>().ColorTemperature.Should().Be(kelvin);
        rig.Last<LightDevice>().Color.Should().BeNull();
        rig.Events.Discovered.OfType<DiscoveredLightDevice>().Last().ColorTemperature!.MaxValue.Should().Be(maxKelvin);

        (rig.Device.Face.Hue, rig.Device.Face.Saturation, rig.Device.Face.Kelvin) = (120, 100, 0);

        await Wait.Until(() => rig.Last<LightDevice>().Color is { Red: 0, Green: 255, Blue: 0 }, "the lamp shows green", rig.Describe);
        rig.Last<LightDevice>().ColorTemperature.Should().BeNull();
    }

    [Fact]
    public async Task A_kasa_lamp_that_is_off_still_reports_its_shade()
    {
        await using var rig = await Rig.ServingAsync("kl430");

        var lamp = rig.Last<LightDevice>();
        lamp.IsOn.Should().BeFalse();
        lamp.Brightness.Should().Be(60);
        lamp.Color!.Hue.Should().Be(120);
    }

    [Fact]
    public async Task A_renamed_device_is_announced_again_and_an_unchanged_one_is_not()
    {
        await using var rig = await Rig.ServingAsync("hs300");
        await rig.NextStateAsync();
        await rig.NextStateAsync();

        rig.Events.Discovered.Should().ContainSingle();
        rig.Device.Face.Name = "Workshop";
        await Wait.Until(() => rig.Events.Discovered.Count == 2, "the new name is announced", rig.Describe);
        rig.Events.Discovered.Last().FriendlyName.Should().Be("Workshop");
    }

    [Fact]
    public async Task A_broadcast_finds_devices_that_nobody_listed()
    {
        SimulatedDevice[] devices = [Rig.Simulate("hs110", 1), Rig.Simulate("l530", 2)];
        await using var rig = new Rig(devices, broadcast: true);
        await rig.StartAsync();

        await rig.HasStateAsync(devices[0]);
        await rig.HasStateAsync(devices[1]);
    }
}
