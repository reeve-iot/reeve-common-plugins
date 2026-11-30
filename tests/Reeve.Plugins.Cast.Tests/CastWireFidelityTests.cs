using AwesomeAssertions;
using Google.Protobuf;
using Reeve.Plugins.Cast.Protocol;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastWireFidelityTests
{
    [Fact]
    public void Serialized_message_carries_protocol_version_and_payload_type_even_at_default()
    {
        var msg = new CastMessage
        {
            ProtocolVersion = CastMessage.Types.ProtocolVersion.Castv210,
            SourceId = "sender-0",
            DestinationId = "receiver-0",
            Namespace = "urn:x-cast:com.google.cast.tp.connection",
            PayloadType = CastMessage.Types.PayloadType.String,
            PayloadUtf8 = "{\"type\":\"CONNECT\"}",
        };

        msg.HasProtocolVersion.Should().BeTrue();
        msg.HasPayloadType.Should().BeTrue();

        var bytes = msg.ToByteArray();

        ContainsSubsequence(bytes, [0x08, 0x00]).Should().BeTrue(
            "field 1 (protocol_version) MUST be serialised — real receivers drop frames without it");
        ContainsSubsequence(bytes, [0x28, 0x00]).Should().BeTrue(
            "field 5 (payload_type) MUST be serialised");

        var back = CastMessage.Parser.ParseFrom(bytes);
        back.Namespace.Should().Be(msg.Namespace);
        back.PayloadUtf8.Should().Be(msg.PayloadUtf8);
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { match = false; break; }
            if (match) return true;
        }
        return false;
    }
}
