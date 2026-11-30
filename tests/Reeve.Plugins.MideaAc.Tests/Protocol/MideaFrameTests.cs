using AwesomeAssertions;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Tests.Protocol;

public class MideaFrameTests
{
    private const string QueryStateBody = "8100ff03ff000200000000000000000000000003";
    private const string CapabilitiesBody = "0100";
    private const string WriteStateBody = "0347507f7f003000000000000000000000000000000000";

    [Theory]
    [InlineData(0x02, "aa21ac00000000000003418100ff03ff000200000000000000000000000003028bdb")]
    [InlineData(0x01, "aa21ac00000000000003418100ff03ff0002000000000000000000000000030169fe")]
    public void Query_state_request_is_rebuilt_byte_for_byte(byte messageId, string expectedHex)
    {
        var frame = MideaFrame.Build(MideaFrameType.Query, 0x41, Convert.FromHexString(QueryStateBody), messageId);

        Convert.ToHexString(frame).Should().BeEquivalentTo(expectedHex.ToUpperInvariant());
    }

    [Fact]
    public void Capabilities_request_is_rebuilt_byte_for_byte()
    {
        var frame = MideaFrame.Build(MideaFrameType.Query, 0xB5, Convert.FromHexString(CapabilitiesBody), 0x01);

        Convert.ToHexString(frame).Should().BeEquivalentTo("AA0FAC00000000000003B5010001E5A6");
    }

    [Fact]
    public void Write_state_request_is_rebuilt_byte_for_byte()
    {
        var frame = MideaFrame.Build(MideaFrameType.Control, 0x40, Convert.FromHexString(WriteStateBody), 0x02);

        Convert.ToHexString(frame).Should()
            .BeEquivalentTo("AA24AC00000000000002400347507F7F003000000000000000000000000000000000029094");
    }

    [Fact]
    public void Build_rejects_a_body_that_would_overflow_the_one_byte_length_field()
    {
        var act = () => MideaFrame.Build(MideaFrameType.Query, 0x41, new byte[250], 0x01);

        act.Should().Throw<ArgumentException>().WithMessage("*one byte*");
    }

    [Theory]
    [MemberData(nameof(GoldenVectors.PlaintextFrameHexes), MemberType = typeof(GoldenVectors))]
    public void Every_captured_frame_parses_with_a_matching_checksum_and_crc(string hex)
    {
        var ok = MideaFrame.TryParse(Convert.FromHexString(hex), out var parsed, out var error);

        ok.Should().BeTrue(error);
        parsed.DeviceType.Should().Be(MideaFrame.AirConditionerDeviceType);
        parsed.PayloadCrcValid.Should().BeTrue("every frame in the capture carries a correct payload CRC8");
    }

    [Fact]
    public void Device_replies_are_tagged_with_protocol_version_three_while_our_requests_carry_zero()
    {
        var replies = GoldenVectors.PlaintextFrames.Where(v => v.Layer == "recv_resp").ToList();
        var requests = GoldenVectors.PlaintextFrames.Where(v => v.Layer == "cmd_frame").ToList();

        replies.Should().NotBeEmpty();
        requests.Should().NotBeEmpty();

        replies.Should().OnlyContain(v => Parse(v.Hex).ProtocolVersion == 3);
        requests.Should().OnlyContain(v => Parse(v.Hex).ProtocolVersion == 0);
    }

    [Fact]
    public void Capabilities_reply_parses_as_a_query_response_carrying_command_0xB5()
    {
        var parsed = Parse("aa29ac00000000000303b5071202010113020101140201011502010116020101170201001a020101dedb");

        parsed.FrameType.Should().Be(MideaFrameType.Query);
        parsed.CommandId.Should().Be(0xB5);

        parsed.Payload.Should().HaveCount(2 + (7 * 4));
        parsed.Payload[1].Should().Be(7, "the second payload byte is the capability count");
    }

    [Fact]
    public void Reply_to_a_write_is_tagged_Control()
    {
        var parsed = Parse("aa22ac00000000000302c00147507f7f0030000000656700000000000000000000fae1");

        parsed.FrameType.Should().Be(MideaFrameType.Control);
        parsed.CommandId.Should().Be(0xC0);
    }

    [Fact]
    public void Parsed_payloads_match_the_independently_extracted_state_payloads()
    {
        var fromFrames = GoldenVectors.PlaintextFrames
            .Select(v => Parse(v.Hex))
            .Where(p => p.CommandId == 0xC0)
            .Select(p => Convert.ToHexString(p.Payload).ToLowerInvariant())
            .ToHashSet();

        var recorded = GoldenVectors.StatePayloads.Select(v => v.Hex.ToLowerInvariant()).ToHashSet();

        recorded.Should().NotBeEmpty();
        recorded.Should().OnlyContain(hex => fromFrames.Contains(hex));
    }

    [Fact]
    public void Round_trip_of_a_built_frame_yields_the_command_body_and_message_id()
    {
        var body = Convert.FromHexString(QueryStateBody);

        var frame = MideaFrame.Build(MideaFrameType.Query, 0x41, body, messageId: 0x07);
        MideaFrame.TryParse(frame, out var parsed, out var error).Should().BeTrue(error);

        parsed.CommandId.Should().Be(0x41);
        parsed.Payload.Should().Equal(new byte[] { 0x41 }.Concat(body).Append((byte)0x07));
    }


    [Fact]
    public void A_flipped_payload_byte_is_rejected_by_the_checksum()
    {
        var frame = Convert.FromHexString("aa22ac00000000000303c00146507f7f003000000065670000000000000000008bbc94");
        frame[12] ^= 0x01;

        MideaFrame.TryParse(frame, out _, out var error).Should().BeFalse();
        error.Should().Contain("checksum");
    }

    [Fact]
    public void A_flipped_checksum_byte_is_rejected()
    {
        var frame = Convert.FromHexString("aa0fac00000000000003b5010001e5a6");
        frame[^1] ^= 0xFF;

        MideaFrame.TryParse(frame, out _, out var error).Should().BeFalse();
        error.Should().Contain("checksum");
    }

    [Fact]
    public void A_frame_whose_declared_length_disagrees_with_the_buffer_is_rejected()
    {
        var frame = Convert.FromHexString("aa0fac00000000000003b5010001e5a6");

        MideaFrame.TryParse(frame.AsSpan(0, frame.Length - 1), out _, out var error).Should().BeFalse();
        error.Should().Contain("declares length");
    }

    [Theory]
    [InlineData("ab0fac00000000000003b5010001e5a6")]
    [InlineData("000fac00000000000003b5010001e5a6")]
    public void A_frame_with_the_wrong_start_byte_is_rejected(string hex)
    {
        MideaFrame.TryParse(Convert.FromHexString(hex), out _, out var error).Should().BeFalse();
        error.Should().Contain("start with");
    }

    [Fact]
    public void A_buffer_too_short_to_be_a_frame_is_rejected_without_reading_past_it()
    {
        MideaFrame.TryParse(Convert.FromHexString("aa03ac"), out _, out var error).Should().BeFalse();
        error.Should().Contain("minimum is");
    }

    [Fact]
    public void A_bad_payload_crc_is_surfaced_but_does_not_fail_the_parse()
    {
        var frame = Convert.FromHexString("aa0fac00000000000003b5010001e5a6");
        frame[^2] ^= 0x01;
        frame[^1] = MideaFrame.Checksum(frame.AsSpan(1, frame.Length - 2));

        MideaFrame.TryParse(frame, out var parsed, out var error).Should().BeTrue(error);
        parsed.PayloadCrcValid.Should().BeFalse();
    }

    private static MideaParsedFrame Parse(string hex)
    {
        MideaFrame.TryParse(Convert.FromHexString(hex), out var parsed, out var error).Should().BeTrue(error);
        return parsed;
    }
}
