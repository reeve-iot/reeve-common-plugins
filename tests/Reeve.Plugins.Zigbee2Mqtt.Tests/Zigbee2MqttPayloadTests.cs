using AwesomeAssertions;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class Zigbee2MqttPayloadTests
{
    [Theory]
    [InlineData("scene_3", DeviceEventTypeTokens.SceneControllerScene, null)]
    [InlineData("1_single", DeviceEventTypeTokens.ButtonSingleClick, 0)]
    [InlineData("2_DOUBLE", DeviceEventTypeTokens.ButtonDoubleClick, 1)]
    [InlineData("3_triple", DeviceEventTypeTokens.ButtonTripleClick, 2)]
    [InlineData("4_hold", DeviceEventTypeTokens.ButtonHold, 3)]
    [InlineData("1_release", DeviceEventTypeTokens.ButtonRelease, 0)]
    [InlineData("1_wiggle", DeviceEventTypeTokens.Raw, null)]
    [InlineData(" single ", DeviceEventTypeTokens.ButtonSingleClick, 0)]
    [InlineData("on", DeviceEventTypeTokens.ButtonSingleClick, 0)]
    [InlineData("1", DeviceEventTypeTokens.ButtonSingleClick, 0)]
    [InlineData("double", DeviceEventTypeTokens.ButtonDoubleClick, 0)]
    [InlineData("triple", DeviceEventTypeTokens.ButtonTripleClick, 0)]
    [InlineData("HOLD", DeviceEventTypeTokens.ButtonHold, 0)]
    [InlineData("release", DeviceEventTypeTokens.ButtonRelease, 0)]
    [InlineData("brightness_up", DeviceEventTypeTokens.Raw, null)]
    public void An_action_maps_to_its_event(string action, string eventType, int? buttonIndex)
    {
        var (type, payload) = Zigbee2MqttPlugin.MapZ2MActionToEvent(action);

        type.Should().Be(eventType);
        payload.ButtonIndex.Should().Be(buttonIndex);
    }

    [Fact]
    public void A_scene_action_carries_the_scene_id_and_an_unknown_action_its_raw_text()
    {
        Zigbee2MqttPlugin.MapZ2MActionToEvent("Scene_kitchen").Payload.SceneId.Should().Be("kitchen");
        Zigbee2MqttPlugin.MapZ2MActionToEvent(" brightness_up ").Payload.Raw.Should().Be(" brightness_up ");
    }

    [Theory]
    [InlineData("online", true)]
    [InlineData(" ONLINE ", true)]
    [InlineData("\"online\"", true)]
    [InlineData("""{"state":"online"}""", true)]
    [InlineData("""{"state":"offline"}""", false)]
    [InlineData("""{"other":"online"}""", false)]
    [InlineData("{not json", false)]
    [InlineData("offline", false)]
    public void Availability_is_online_only_for_the_online_state(string payload, bool online)
    {
        Zigbee2MqttPlugin.ParseOnline(payload).Should().Be(online);
    }
}
