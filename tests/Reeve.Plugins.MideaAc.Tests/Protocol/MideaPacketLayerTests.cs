using System.Globalization;
using System.Security.Cryptography;
using AwesomeAssertions;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Tests.Protocol;

public class MideaPacketLayerTests
{
    [Fact]
    public void Every_captured_request_packet_is_rebuilt_byte_for_byte()
    {
        var sent = GoldenVectors.Packets.Where(v => v.Layer == "sent_packet").ToList();
        sent.Should().HaveCountGreaterThan(3, "the capture contains several distinct requests");

        foreach (var vector in sent)
        {
            var packet = vector.Bytes;
            var frame = MideaSecurity.DecryptCommandBody(packet.AsSpan(40..^16));

            var rebuilt = Midea5a5aPacket.Build(frame, DeviceIdOf(packet), TimestampOf(packet));

            rebuilt.Should().Equal(packet, "packet {0} must be reproduced exactly", vector.Hex[..16]);
        }
    }

    [Fact]
    public void Every_captured_packet_unwraps_to_a_parsable_frame()
    {
        foreach (var vector in GoldenVectors.Packets)
        {
            Midea5a5aPacket.TryUnwrap(vector.Bytes, out var frame, out var error).Should().BeTrue(error);
            MideaFrame.TryParse(frame, out _, out var frameError).Should().BeTrue(frameError);
        }
    }

    [Fact]
    public void A_packet_whose_signature_was_tampered_with_is_refused()
    {
        var packet = GoldenVectors.Packets[0].Bytes;
        packet[^1] ^= 0x01;

        Midea5a5aPacket.TryUnwrap(packet, out _, out var error).Should().BeFalse();
        error.Should().Contain("signature");
    }

    [Fact]
    public void A_packet_with_a_wrong_declared_length_is_refused()
    {
        var packet = GoldenVectors.Packets[0].Bytes;
        packet[4] = (byte)(packet[4] - 16);

        Midea5a5aPacket.TryUnwrap(packet, out _, out var error).Should().BeFalse();
        error.Should().Contain("declares");
    }

    [Fact]
    public void A_packet_without_the_5a5a_marker_is_refused()
    {
        var packet = GoldenVectors.Packets[0].Bytes;
        packet[1] = 0x5B;

        Midea5a5aPacket.TryUnwrap(packet, out _, out var error).Should().BeFalse();
        error.Should().Contain("5a5a");
    }

    [Fact]
    public void A_truncated_packet_is_refused_rather_than_indexed_out_of_range()
    {
        Midea5a5aPacket.TryUnwrap(GoldenVectors.Packets[0].Bytes.AsSpan(0, 20), out _, out var error)
            .Should().BeFalse();
        error.Should().Contain("minimum");
    }

    [Fact]
    public void The_device_id_is_written_as_a_full_64_bit_little_endian_value()
    {
        const ulong deviceId = 153_931_628_395_233;

        var packet = Midea5a5aPacket.Build(new byte[16], deviceId, DateTimeOffset.Now);

        BitConverter.ToUInt64(packet, 20).Should().Be(deviceId);
    }

    [Theory]
    [MemberData(nameof(GoldenVectors.EnvelopeHexes), MemberType = typeof(GoldenVectors))]
    public void Every_captured_envelope_declares_a_length_consistent_with_its_own_size(string hex)
    {
        var envelope = Convert.FromHexString(hex);

        var declared = ((envelope[2] << 8) | envelope[3]) + 8;

        declared.Should().Be(envelope.Length);
        envelope[4].Should().Be(0x20);
    }

    [Fact]
    public void Captured_handshake_replies_decode_to_a_64_byte_body()
    {
        var handshakes = GoldenVectors.Envelopes
            .Select(v => v.Bytes)
            .Where(b => (b[5] & 0x0F) == 0x01)
            .ToList();

        handshakes.Should().NotBeEmpty("the capture includes real handshake replies");

        foreach (var envelope in handshakes)
        {
            var status = Midea8370Codec.TryDecode(envelope, sessionKey: [], out var message, out var consumed, out var error);

            status.Should().Be(Midea8370DecodeStatus.Ok, error);
            consumed.Should().Be(envelope.Length);
            message.Payload.Should().HaveCount(MideaSecurity.HandshakeResponseLength);
        }
    }

    [Fact]
    public void An_encrypted_envelope_round_trips_through_encode_and_decode()
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var payload = GoldenVectors.Packets[1].Bytes;

        var envelope = Midea8370Codec.Encode(payload, Midea8370MessageType.EncryptedRequest, 0x2B45, key);
        var status = Midea8370Codec.TryDecode(envelope, key, out var message, out var consumed, out var error);

        status.Should().Be(Midea8370DecodeStatus.Ok, error);
        consumed.Should().Be(envelope.Length);
        message.Payload.Should().Equal(payload);
        message.Correlation.Should().Be(0x2B45);
    }

    [Fact]
    public void An_88_byte_packet_produces_the_same_envelope_shape_the_device_accepted()
    {
        var reference = GoldenVectors.Envelopes.First(v => v.Len == 134).Bytes;
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);

        var envelope = Midea8370Codec.Encode(new byte[88], Midea8370MessageType.EncryptedRequest, 0x1234, key);

        envelope.Should().HaveCount(reference.Length);
        envelope.AsSpan(0, 6).ToArray().Should().Equal(reference.AsSpan(0, 6).ToArray());
    }

    [Fact]
    public void A_prefix_of_an_envelope_asks_for_more_data_instead_of_failing()
    {
        var envelope = GoldenVectors.Envelopes.First(v => (v.Bytes[5] & 0x0F) == 0x01).Bytes;

        for (var length = 0; length < envelope.Length; length++)
        {
            var status = Midea8370Codec.TryDecode(envelope.AsSpan(0, length), [], out _, out var consumed, out _);

            status.Should().Be(Midea8370DecodeStatus.NeedMoreData, "a {0}-byte prefix is incomplete, not invalid", length);
            consumed.Should().Be(0);
        }
    }

    [Fact]
    public void Two_concatenated_envelopes_decode_one_at_a_time()
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var first = Midea8370Codec.Encode(new byte[88], Midea8370MessageType.EncryptedRequest, 1, key);
        var second = Midea8370Codec.Encode(new byte[104], Midea8370MessageType.EncryptedRequest, 2, key);
        var stream = first.Concat(second).ToArray();

        Midea8370Codec.TryDecode(stream, key, out var a, out var consumedA, out _).Should().Be(Midea8370DecodeStatus.Ok);
        consumedA.Should().Be(first.Length);
        a.Correlation.Should().Be(1);

        Midea8370Codec.TryDecode(stream.AsSpan(consumedA), key, out var b, out var consumedB, out _).Should().Be(Midea8370DecodeStatus.Ok);
        consumedB.Should().Be(second.Length);
        b.Correlation.Should().Be(2);
    }

    [Fact]
    public void An_envelope_decrypted_with_the_wrong_session_key_fails_its_signature()
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var envelope = Midea8370Codec.Encode(new byte[88], Midea8370MessageType.EncryptedRequest, 7, key);

        var status = Midea8370Codec.TryDecode(
            envelope, RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength), out _, out _, out var error);

        status.Should().Be(Midea8370DecodeStatus.Invalid);
        error.Should().Contain("signature");
    }

    [Fact]
    public void An_envelope_with_a_tampered_body_fails_its_signature()
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var envelope = Midea8370Codec.Encode(new byte[88], Midea8370MessageType.EncryptedRequest, 7, key);
        envelope[20] ^= 0x01;

        Midea8370Codec.TryDecode(envelope, key, out _, out _, out var error)
            .Should().Be(Midea8370DecodeStatus.Invalid);
        error.Should().Contain("signature");
    }

    [Fact]
    public void A_buffer_that_is_not_an_envelope_is_invalid_rather_than_incomplete()
    {
        var status = Midea8370Codec.TryDecode(new byte[] { 0x83, 0x71, 0, 64, 0x20, 1, 0, 0 }, [], out _, out _, out var error);

        status.Should().Be(Midea8370DecodeStatus.Invalid);
        error.Should().Contain("8370");
    }

    private static ulong DeviceIdOf(byte[] packet) => BitConverter.ToUInt64(packet, 20);

    private static DateTimeOffset TimestampOf(byte[] packet)
    {
        var digits = string.Concat(packet.AsSpan(12, 8).ToArray().Reverse().Select(b => b.ToString("00", CultureInfo.InvariantCulture)));

        return new DateTimeOffset(
            DateTime.ParseExact(digits, "yyyyMMddHHmmssff", CultureInfo.InvariantCulture),
            TimeSpan.Zero);
    }
}
