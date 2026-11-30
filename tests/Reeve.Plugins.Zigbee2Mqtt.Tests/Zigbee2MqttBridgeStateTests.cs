using AwesomeAssertions;
using Reeve.Plugins.Zigbee2Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class Zigbee2MqttBridgeStateTests
{
    [Theory]
    [InlineData("online", true, "online")]
    [InlineData("offline", false, "offline")]
    [InlineData("{\"state\":\"online\"}", true, "online")]
    [InlineData("{\"state\":\"offline\"}", false, "offline")]
    [InlineData("\"online\"", true, "online")]
    [InlineData("  ONLINE  ", true, "ONLINE")]
    [InlineData(" {\"state\": \"online\"} ", true, "online")]
    public void ParseBridgeState_AcceptsPlainAndJsonForms(string payload, bool expectedOnline, string expectedState)
    {
        var (isOnline, state) = Zigbee2MqttPlugin.ParseBridgeState(payload);

        isOnline.Should().Be(expectedOnline);
        state.Should().Be(expectedState);
    }
}
