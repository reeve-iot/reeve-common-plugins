using System.Text.Json;
using Microsoft.Extensions.Logging;
using AwesomeAssertions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Zigbee2Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class ChannelMappingTests
{
    private static TypedDiscoveredDevice Discover(string exposesJson)
    {
        var payload = $$"""
        {
          "ieee_address": "0xgang01",
          "friendly_name": "gniazdko_balkon",
          "type": "Router",
          "definition": { "model": "TestModel", "exposes": [{{exposesJson}}] }
        }
        """;

        using var doc = JsonDocument.Parse(payload);
        return Zigbee2MqttPlugin.ParseTypedDiscoveredDevice(doc.RootElement)!;
    }

    private static string Gang(string ep, int access = 7) => $$"""
        {"type":"switch","endpoint":"{{ep}}","features":[
          {"type":"binary","name":"state","label":"State","property":"state_{{ep}}","endpoint":"{{ep}}",
           "access":{{access}},"value_on":"ON","value_off":"OFF","value_toggle":"TOGGLE",
           "description":"On/off state of the switch"}]}
        """;

    private const string SingleGang = """
        {"type":"switch","features":[
          {"type":"binary","name":"state","label":"State","property":"state","access":7,
           "value_on":"ON","value_off":"OFF","value_toggle":"TOGGLE",
           "description":"On/off state of the switch"}]}
        """;

    private const string PowerMetrics = """
        {"type":"numeric","name":"power","label":"Power","property":"power","access":1,"unit":"W"},
        {"type":"numeric","name":"energy","label":"Energy","property":"energy","access":1,"unit":"kWh"},
        {"type":"numeric","name":"voltage","label":"Voltage","property":"voltage","access":1,"unit":"V"},
        {"type":"numeric","name":"current","label":"Current","property":"current","access":1,"unit":"A"}
        """;

    [Fact]
    public void TwoGangOutlet_DuplicateVendorLabels_AreDisambiguatedByPosition()
    {
        var d = (DiscoveredOutletDevice)Discover($"{Gang("l1")},{Gang("l2")},{PowerMetrics}");

        d.Channels.Select(c => c.Name).Should().Equal("State 1", "State 2");
    }

    [Fact]
    public void TwoGangOutlet_IndexAndStateKeyAreUnchanged()
    {
        var d = (DiscoveredOutletDevice)Discover($"{Gang("l1")},{Gang("l2")},{PowerMetrics}");

        d.Channels.Select(c => (c.Index, c.StateKey))
            .Should().Equal((1, "state_l1"), (2, "state_l2"));
        d.Channels.Select(c => c.SourceId).Should().Equal("l1", "l2");
    }

    [Fact]
    public void DisambiguatedLabelNumberAlwaysMatchesTheChannelIndex()
    {
        var d = (DiscoveredSwitchDevice)Discover($"{Gang("l1")},{Gang("l2")},{Gang("l3")}");

        d.Channels.Select(c => c.Name).Should().Equal("State 1", "State 2", "State 3");
        d.Channels.Select(c => c.Index).Should().Equal(1, 2, 3);
    }

    [Fact]
    public void SingleGangPlug_KeepsTheLiteralStateLabelAndTheBareStateKey()
    {
        var d = (DiscoveredOutletDevice)Discover($"{SingleGang},{PowerMetrics}");

        d.Channels.Should().ContainSingle();
        d.Channels.Single().Name.Should().Be("State");
        d.Channels.Single().Index.Should().Be(1);
        d.Channels.Single().StateKey.Should().Be("state");
        d.Channels.Single().SourceId.Should().Be("state");
    }

    [Fact]
    public void LeftRightRocker_SurfacesBothGangs_LeftFirst()
    {
        var d = (DiscoveredSwitchDevice)Discover($"{Gang("left")},{Gang("right")}");

        d.Channels.Select(c => (c.Index, c.Name, c.StateKey))
            .Should().Equal((1, "State 1", "state_left"), (2, "State 2", "state_right"));
    }

    [Fact]
    public void LeftCenterRightRocker_OrdersPositionally()
    {
        var d = (DiscoveredSwitchDevice)Discover($"{Gang("left")},{Gang("center")},{Gang("right")}");

        d.Channels.Select(c => (c.Index, c.StateKey))
            .Should().Equal((1, "state_left"), (2, "state_center"), (3, "state_right"));
    }

    [Fact]
    public void TopBottomRocker_SurfacesInPhysicalOrder()
    {
        var d = (DiscoveredSwitchDevice)Discover($"{Gang("top")},{Gang("bottom")}");

        d.Channels.Select(c => (c.Index, c.StateKey))
            .Should().Equal((1, "state_top"), (2, "state_bottom"));
    }

    [Fact]
    public void NumericEndpoints_OrderNumericallyNotLexicographically()
    {
        var d = (DiscoveredSwitchDevice)Discover($"{Gang("1")},{Gang("10")},{Gang("2")}");

        d.Channels.Select(c => c.StateKey).Should().Equal("state_1", "state_2", "state_10");
    }

    [Fact]
    public void TwelveGangBoard_OrdersStateGangsOrdinally()
    {
        var json = string.Join(",", Enumerable.Range(1, 12).Select(n => Gang($"l{n}")));
        var d = (DiscoveredSwitchDevice)Discover(json);

        d.Channels.Select(c => c.StateKey).Should()
            .Equal("state_l1", "state_l10", "state_l11", "state_l12", "state_l2", "state_l3", "state_l4",
                   "state_l5", "state_l6", "state_l7", "state_l8", "state_l9");

        d.Channels.Select(c => c.Name).Should().OnlyHaveUniqueItems();
        d.Channels.Single(c => c.StateKey == "state_l10").Name.Should().Be("State 2");
    }

    [Fact]
    public void MixedStateAndNamedEndpoints_StatePropertiesComeFirstThenTheRestInPhysicalOrder()
    {
        var d = (DiscoveredOutletDevice)Discover(
            $"{Gang("master")},{Gang("light")},{Gang("left")},{Gang("right")},{PowerMetrics}");

        d.Channels.Select(c => (c.Index, c.StateKey)).Should()
            .Equal((1, "state_left"), (2, "state_light"), (3, "state_right"), (4, "state_master"));
    }

    [Fact]
    public void TuyaStateReversalConfigFlag_IsNotTreatedAsAGang()
    {
        var d = (DiscoveredSwitchDevice)Discover($$"""
            {{Gang("l1")}},{{Gang("l2")}},
            {"type":"binary","name":"state_reversal","label":"State reversal","property":"state_reversal",
             "access":7,"value_on":"ON","value_off":"OFF"}
            """);

        d.Channels.Select(c => c.StateKey).Should().Equal("state_l1", "state_l2");
        d.UnmappedProperties!.Select(p => p.Key).Should().Contain("state_reversal");
    }

    [Fact]
    public void AutoLockSwitch_KeepsNameStateButIsNotAGang()
    {
        var d = (DiscoveredSwitchDevice)Discover($$"""
            {{SingleGang}},
            {"type":"switch","label":"Auto lock","features":[
              {"type":"binary","name":"state","label":"State","property":"auto_lock","access":7,
               "value_on":"AUTO","value_off":"MANUAL"}]}
            """);

        d.Channels.Select(c => c.StateKey).Should().Equal("state");
        d.UnmappedProperties!.Select(p => p.Key).Should().Contain("auto_lock");
    }

    [Fact]
    public void DeliberateVendorLabels_AreNotOverwritten()
    {
        var d = (DiscoveredSwitchDevice)Discover($$"""
            {"type":"switch","endpoint":"l1","features":[
              {"type":"binary","name":"state","label":"Ceiling","property":"state_l1","endpoint":"l1","access":7,
               "value_on":"ON","value_off":"OFF"}]},
            {"type":"switch","endpoint":"l2","features":[
              {"type":"binary","name":"state","label":"Wall","property":"state_l2","endpoint":"l2","access":7,
               "value_on":"ON","value_off":"OFF"}]}
            """);

        d.Channels.Select(c => c.Name).Should().Equal("Ceiling", "Wall");
    }
}
