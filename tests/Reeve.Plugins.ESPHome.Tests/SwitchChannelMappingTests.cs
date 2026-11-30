using AwesomeAssertions;
using Google.Protobuf;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class SwitchChannelMappingTests
{
    private static readonly IReadOnlyDictionary<string, int> DeskAndLamp =
        new Dictionary<string, int> { ["desk"] = 4, ["lamp"] = 7 };

    [Fact]
    public void Switches_form_one_device_whose_channels_carry_the_assigned_numbers()
    {
        var device = Map([Switch(9, "lamp", "Lamp"), Switch(4, "desk", "Desk")], DeskAndLamp, "Workshop")
            .OfType<DiscoveredSwitchDevice>().Single();

        device.SourceId.Should().Be(ESPHomeDiscoveryMapper.SwitchesSourceId("node"));
        device.Channels.Select(c => (c.Index, c.SourceId, c.Name, c.StateKey)).Should().Equal(
            (4, "desk", "Desk", "switch.channels[4].isOn"), (7, "lamp", "Lamp", "switch.channels[7].isOn"));
    }

    [Fact]
    public void The_device_is_named_after_the_node_and_only_falls_back_to_a_switch()
    {
        var entities = new IMessage[] { Switch(1, "desk", "Desk"), Switch(2, "lamp", "Lamp") };

        Map(entities, DeskAndLamp, "Workshop").Single().FriendlyName.Should().Be("Workshop");
        Map(entities, DeskAndLamp, null).Single().FriendlyName.Should().Be("Desk");
    }

    [Fact]
    public void Each_replacement_names_the_old_per_entity_device_and_its_channel_zero()
    {
        var device = Map([Switch(1, "desk", "Desk"), Switch(2, "lamp", "Lamp")], DeskAndLamp, "Workshop").Single();

        device.Replacements.Should().NotBeNull();
        device.Replacements!.Select(r => (r.OldSourceId, r.OldChannelSourceId, r.OldChannelNumber, r.NewSourceId, r.NewChannelNumber))
            .Should().Equal(
                ("node/desk", null, (int?)0, device.SourceId, 4),
                ("node/lamp", null, (int?)0, device.SourceId, 7));
    }

    [Fact]
    public void An_entity_called_switches_does_not_share_the_collapsed_devices_source_id()
    {
        var sensor = new ListEntitiesSensorResponse { Key = 3, ObjectId = "switches", Name = "Switches", DeviceClass = "temperature" };

        var devices = Map([Switch(1, "desk", "Desk"), sensor], DeskAndLamp, "Workshop");

        devices.Select(d => d.SourceId).Should().OnlyHaveUniqueItems().And.Contain("node/switches");
    }

    [Fact]
    public void A_switch_without_an_assigned_number_or_object_id_is_not_a_channel()
    {
        var devices = Map([Switch(1, "desk", "Desk"), Switch(2, "", "Nameless"), Switch(3, "new", "New")], DeskAndLamp, "Workshop");

        devices.OfType<DiscoveredSwitchDevice>().Single().Channels.Select(c => c.SourceId).Should().Equal("desk");
    }

    [Fact]
    public void Other_entity_kinds_keep_their_per_entity_devices()
    {
        var climate = new ListEntitiesClimateResponse { Key = 5, ObjectId = "thermostat", Name = "Thermostat" };

        Map([Switch(1, "desk", "Desk"), climate], DeskAndLamp, "Workshop").Select(d => d.SourceId)
            .Should().BeEquivalentTo("node/thermostat", ESPHomeDiscoveryMapper.SwitchesSourceId("node"));
    }

    private static IReadOnlyList<TypedDiscoveredDevice> Map(
        IEnumerable<IMessage> entities, IReadOnlyDictionary<string, int> numbers, string? nodeName) =>
        ESPHomeDiscoveryMapper.MapEntitiesToDevices(entities, "node", nodeName, numbers);

    private static ListEntitiesSwitchResponse Switch(uint key, string objectId, string name) => new()
    {
        Key = key,
        ObjectId = objectId,
        Name = name
    };
}
