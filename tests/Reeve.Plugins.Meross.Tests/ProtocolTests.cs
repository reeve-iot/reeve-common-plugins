using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Tests;

public sealed class ProtocolTests
{
    private const string MessageId = "0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("pippo", "6e5df93a7dfdaaf561ad132464426e45")]
    [InlineData("", "224dd730e3a37f3a004dbf08aaaef729")]
    public void A_message_is_signed_with_the_digest_a_device_computes(string key, string reference)
    {
        var message = MerossMessage.Build("Appliance.System.All", "GET", [], key, MessageId, 1700000000);

        message["header"]!["sign"]!.GetValue<string>().Should().Be(reference);
    }

    [Fact]
    public void A_reply_cut_off_by_the_device_is_named_as_such()
    {
        var act = () => MerossMessage.ReadReply("{\"header\":{\"method\":\"GETACK\"", "Appliance.Hub.Sensor.All", "GET");

        act.Should().Throw<MerossProtocolException>().WithMessage("*cut off*");
    }

    [Fact]
    public void An_answer_to_another_request_is_refused()
    {
        var reply = new JsonObject
        {
            ["header"] = new JsonObject { ["method"] = "GETACK", ["namespace"] = "Appliance.Control.ToggleX" },
            ["payload"] = new JsonObject(),
        };

        var act = () => MerossMessage.ReadReply(reply.ToJsonString(), "Appliance.System.All", "GET");

        act.Should().Throw<MerossProtocolException>();
    }

    [Fact]
    public void An_invalid_key_error_does_not_repeat_the_key()
    {
        var reply = new JsonObject
        {
            ["header"] = new JsonObject { ["method"] = "ERROR", ["namespace"] = "Appliance.System.All" },
            ["payload"] = new JsonObject { ["error"] = new JsonObject { ["code"] = 5001 } },
        };

        var act = () => MerossMessage.ReadReply(reply.ToJsonString(), "Appliance.System.All", "GET");

        act.Should().Throw<MerossKeyException>();
    }
}
