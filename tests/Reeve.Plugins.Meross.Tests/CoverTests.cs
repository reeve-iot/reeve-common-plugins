using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Meross.Tests;

public sealed class CoverTests
{
    [Fact]
    public async Task A_garage_door_opener_is_a_garage_cover()
    {
        await using var rig = await Rig.StartedAsync("msg100");

        var described = rig.Described<DiscoveredCoverDevice>();
        described.Position.IsControllable.Should().BeFalse();
        described.StateControl!.AllowedValues.Should().Equal(CoverStateTokens.Open, CoverStateTokens.Close);

        var state = rig.State<CoverDevice>();
        state.State.Should().Be(CoverStateTokens.Close);
        state.Position.Should().Be(0);
        state.DeviceClass.Should().Be(CoverDeviceClassTokens.Garage);
    }

    [Fact]
    public async Task Opening_and_closing_a_garage_door_sends_the_message_a_real_opener_acknowledged()
    {
        await using var rig = await Rig.StartedAsync("msg100");

        await rig.SendAsync(DeviceCommandValue.Enum("cover.state", CoverStateTokens.Open), DeviceType.Cover);

        rig.State<CoverDevice>().State.Should().Be(CoverStateTokens.Close);
        rig.Device.FinishMovement();
        await rig.Eventually(() => rig.State<CoverDevice>().State == CoverStateTokens.Open, "the door is seen open");
        rig.State<CoverDevice>().Position.Should().Be(100);

        await rig.SendAsync(DeviceCommandValue.Enum("cover.state", CoverStateTokens.Close), DeviceType.Cover);

        var recorded = rig.Device.RecordedSets.Single();
        var sent = rig.Device.Sets.Last();
        sent.Namespace.Should().Be(recorded.Namespace);
        JsonNode.DeepEquals(sent.Payload, recorded.Payload).Should().BeTrue();
        rig.State<CoverDevice>().State.Should().Be(CoverStateTokens.Open);
        rig.Device.FinishMovement();
        await rig.Eventually(() => rig.State<CoverDevice>().State == CoverStateTokens.Close, "the door is seen closed");
    }

    [Fact]
    public async Task A_garage_door_cannot_be_stopped_or_set_half_open()
    {
        await using var rig = await Rig.StartedAsync("msg100");

        var stop = () => rig.SendAsync(DeviceCommandValue.Enum("cover.state", CoverStateTokens.Stop), DeviceType.Cover);
        var half = () => rig.SendAsync(DeviceCommandValue.Number("cover.position", 50), DeviceType.Cover);

        await stop.Should().ThrowAsync<NotSupportedException>();
        await half.Should().ThrowAsync<NotSupportedException>();
        rig.Device.Sets.Should().BeEmpty();
    }

    [Fact]
    public async Task An_opener_for_three_doors_reports_each_enabled_door()
    {
        await using var rig = await Rig.StartedAsync("msg200");

        rig.Sink.Discovered.Select(device => device.SourceId).Should().BeEquivalentTo($"{Rig.Root}:door1", $"{Rig.Root}:door2");

        await rig.SendAsync(DeviceCommandValue.Enum("cover.state", CoverStateTokens.Open), DeviceType.Cover, $"{Rig.Root}:door2");

        rig.Device.Sets.Single().Payload["state"]!["channel"]!.GetValue<int>().Should().Be(2);
        rig.Device.FinishMovement();
        await rig.Eventually(() => rig.State<CoverDevice>($"{Rig.Root}:door2").State == CoverStateTokens.Open, "the second door is seen open");
        rig.State<CoverDevice>($"{Rig.Root}:door1").State.Should().Be(CoverStateTokens.Close);
    }

    [Fact]
    public async Task A_roller_shutter_reports_its_position_and_whether_it_moves()
    {
        await using var rig = await Rig.StartedAsync("mrs100");

        var state = rig.State<CoverDevice>();
        state.Position.Should().Be(95);
        state.State.Should().Be(CoverStateTokens.Open);
        state.Moving.Should().BeFalse();

        rig.Device.Change((_, replies) => replies["Appliance.RollerShutter.State"]["state"]![0]!["state"] = 2);
        await rig.Eventually(() => rig.State<CoverDevice>().Moving == true, "the shutter is seen moving");

        rig.State<CoverDevice>().State.Should().Be(CoverStateTokens.Closing);
    }

    [Theory]
    [InlineData(CoverStateTokens.Open, 100)]
    [InlineData(CoverStateTokens.Close, 0)]
    [InlineData(CoverStateTokens.Stop, -1)]
    public async Task A_roller_shutter_command_is_the_message_a_real_shutter_acknowledged(string token, int position)
    {
        await using var rig = await Rig.StartedAsync("mrs100");

        await rig.SendAsync(DeviceCommandValue.Enum("cover.state", token), DeviceType.Cover);

        var recorded = rig.Device.RecordedSets.Single(set => set.Payload["position"]!["position"]!.GetValue<int>() == position);
        JsonNode.DeepEquals(rig.Device.Sets.Single().Payload, recorded.Payload).Should().BeTrue();
    }

    [Fact]
    public async Task A_roller_shutter_moves_to_a_position()
    {
        await using var rig = await Rig.StartedAsync("mrs100");

        await rig.SendAsync(DeviceCommandValue.Number("cover.position", 30), DeviceType.Cover);

        rig.State<CoverDevice>().State.Should().Be(CoverStateTokens.Closing);
        rig.State<CoverDevice>().Moving.Should().BeTrue();
        rig.Device.FinishMovement();
        await rig.Eventually(() => rig.State<CoverDevice>().Position == 30, "the shutter is seen at its position");
        rig.State<CoverDevice>().State.Should().Be(CoverStateTokens.Open);
        rig.State<CoverDevice>().Moving.Should().BeFalse();
    }

    [Fact]
    public async Task An_uncalibrated_shutter_reports_no_position()
    {
        var rig = new Rig("mrs100");
        await using var _ = rig;
        rig.Device.Change((_, replies) => replies["Appliance.RollerShutter.Position"]["position"]![0]!["position"] = -1);

        await rig.StartAsync();

        rig.State<CoverDevice>().Position.Should().BeNull();
        rig.State<CoverDevice>().State.Should().BeNull();
    }

    [Fact]
    public async Task A_shutter_on_firmware_without_positions_only_opens_and_closes_fully()
    {
        await using var rig = await Rig.StartedAsync("mrs100-legacy");

        rig.Described<DiscoveredCoverDevice>().Position.IsControllable.Should().BeFalse();

        var half = () => rig.SendAsync(DeviceCommandValue.Number("cover.position", 50), DeviceType.Cover);
        await half.Should().ThrowAsync<NotSupportedException>();
        rig.Device.Sets.Should().BeEmpty();

        await rig.SendAsync(DeviceCommandValue.Number("cover.position", 0), DeviceType.Cover);

        rig.Device.RecordedSets.Should().Contain(recorded => JsonNode.DeepEquals(recorded.Payload, rig.Device.Sets.Single().Payload));
    }
}
