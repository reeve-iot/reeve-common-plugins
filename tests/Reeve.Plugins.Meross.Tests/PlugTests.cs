using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Meross.Tests;

public sealed class PlugTests
{
    [Fact]
    public async Task A_metering_plug_is_an_outlet_with_its_recorded_readings()
    {
        await using var rig = await Rig.StartedAsync("mss310-toggle");

        var described = rig.Described<DiscoveredOutletDevice>();
        described.FriendlyName.Should().Be("Meross mss310");
        described.Channels.Should().ContainSingle().Which.Index.Should().Be(1);
        described.PowerWatts.Should().NotBeNull();
        described.EnergyKWh.Should().NotBeNull();

        var state = rig.State<OutletDevice>();
        state.Online.Should().BeTrue();
        state.Channels.Should().ContainSingle().Which.IsOn.Should().BeTrue();
        state.Power!.Power.Should().BeApproximately(11.242, 1e-9);
        state.Power.Voltage.Should().BeApproximately(238.7, 1e-9);
        state.Power.Current.Should().BeApproximately(0.063, 1e-9);
        state.Power.Energy.Should().Be(468);
        state.ReportedKeys.Should().BeNull();
    }

    [Fact]
    public async Task Switching_a_plug_sends_the_message_a_real_device_acknowledged()
    {
        await using var rig = await Rig.StartedAsync("mss310r");

        await rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", false), DeviceType.Outlet);

        var sent = rig.Device.Sets.Should().ContainSingle().Subject;
        var recorded = rig.Device.RecordedSets.First(set => set.Payload["togglex"]!["onoff"]!.GetValue<int>() == 0);
        sent.Namespace.Should().Be(recorded.Namespace);
        JsonNode.DeepEquals(sent.Payload, recorded.Payload).Should().BeTrue();
        rig.State<OutletDevice>().Channels.Single().IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task A_plug_with_the_old_toggle_message_is_switched_with_it()
    {
        await using var rig = await Rig.StartedAsync("mss210");

        rig.State<OutletDevice>().Channels.Single().IsOn.Should().BeFalse();
        rig.State<OutletDevice>().Power.Should().BeNull();

        await rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[1].isOn", true), DeviceType.Outlet);

        rig.Device.Sets.Should().ContainSingle().Which.Namespace.Should().Be("Appliance.Control.Toggle");
        rig.State<OutletDevice>().Channels.Single().IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task A_power_strip_exposes_its_sockets_and_leaves_out_the_master_channel()
    {
        var rig = new Rig("mss310r");
        await using var _ = rig;
        rig.Device.Change((state, _) => state["togglex"] = new JsonArray(
            Socket(0, 1), Socket(1, 1), Socket(2, 0), Socket(3, 1)));

        await rig.StartAsync();

        rig.State<OutletDevice>().Channels.Select(channel => (channel.Index, channel.IsOn))
            .Should().Equal((1, true), (2, false), (3, true));

        await rig.SendAsync(DeviceCommandValue.Toggle("outlet.channels[2].isOn", true), DeviceType.Outlet);

        rig.Device.Sets.Single().Payload["togglex"]!["channel"]!.GetValue<int>().Should().Be(2);
        rig.State<OutletDevice>().Channels.Single(channel => channel.Index == 2).IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task A_command_for_a_channel_the_device_lacks_is_refused_before_anything_is_sent()
    {
        await using var rig = await Rig.StartedAsync("mss310r");

        var act = () => rig.Plugin.SendDeviceCommandAsync(
            Rig.Root,
            new DeviceCommand(DeviceType.Outlet,
            [
                DeviceCommandValue.Toggle("outlet.channels[1].isOn", false),
                DeviceCommandValue.Toggle("outlet.channels[7].isOn", false),
            ]),
            CancellationToken.None);

        await act.Should().ThrowAsync<NotSupportedException>();
        rig.Device.Sets.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reading_the_device_refuses_is_reported_as_absent()
    {
        var rig = new Rig("mss310r");
        await using var _ = rig;
        rig.Device.Change((_, replies) => replies.Remove("Appliance.Control.Electricity"));

        await rig.StartAsync();

        var power = rig.State<OutletDevice>().Power!;
        power.Power.Should().BeNull();
        power.Voltage.Should().BeNull();
        power.Energy.Should().Be(0);
    }

    [Fact]
    public async Task The_daily_consumption_is_asked_for_less_often_than_the_state()
    {
        await using var rig = await Rig.StartedAsync("mss310r");

        await rig.Eventually(() => rig.Device.Requests.Count(r => r.Namespace == "Appliance.Control.Electricity") >= 5, "five polls ran");

        rig.Device.Requests.Count(r => r.Namespace == "Appliance.Control.ConsumptionX").Should().Be(1);
    }

    private static JsonObject Socket(int channel, int onoff) => new() { ["channel"] = channel, ["onoff"] = onoff };

    [Theory]
    [InlineData("2024-04-29T22:59:00Z", 468)]
    [InlineData("2024-04-29T23:01:00Z", 0)]
    public async Task The_energy_of_an_earlier_day_is_not_reported_as_todays(string deviceTime, double energy)
    {
        var rig = new Rig("mss310-toggle");
        await using var _ = rig;
        rig.Device.ChangeTime(DateTimeOffset.Parse(deviceTime, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeSeconds());

        await rig.StartAsync();

        rig.State<OutletDevice>().Power!.Energy.Should().Be(energy);
    }
}
