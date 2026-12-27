using System.Text;
using AwesomeAssertions;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Tests;

public sealed class ProtocolCodecTests
{
    [Fact]
    public void A_value_longer_than_255_bytes_is_split_and_read_back_whole()
    {
        var key = Enumerable.Range(0, 384).Select(index => (byte)index).ToArray();

        var encoded = new Tlv8().Add(TlvType.State, 3).Add(TlvType.PublicKey, key).Add(TlvType.Proof, [1, 2, 3]).Encode();
        var decoded = Tlv8.Decode(encoded);

        encoded.Length.Should().Be(3 + 2 + 255 + 2 + 129 + 5);
        decoded.GetByte(TlvType.State).Should().Be(3);
        decoded.Get(TlvType.PublicKey).Should().Equal(key);
        decoded.Get(TlvType.Proof).Should().Equal(1, 2, 3);
    }

    [Fact]
    public void A_pairing_message_cut_inside_a_value_is_refused()
    {
        var act = () => Tlv8.Decode([TlvType.Salt, 16, 1, 2, 3]);

        act.Should().Throw<HapProtocolException>();
    }

    [Fact]
    public void A_response_is_parsed_only_once_its_whole_body_has_arrived()
    {
        var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/hap+json\r\nContent-Length: 7\r\n\r\n{\"a\":1}");

        HapHttp.TryParse(bytes.AsSpan(0, bytes.Length - 1), out _, out _).Should().BeFalse();
        HapHttp.TryParse(bytes, out var message, out var consumed).Should().BeTrue();

        consumed.Should().Be(bytes.Length);
        message!.IsEvent.Should().BeFalse();
        message.StatusCode.Should().Be(200);
        Encoding.ASCII.GetString(message.Body).Should().Be("{\"a\":1}");
    }

    [Fact]
    public void A_chunked_response_is_assembled_and_the_next_message_is_left_in_the_buffer()
    {
        var bytes = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n4\r\n{\"a\"\r\n3\r\n:1}\r\n0\r\n\r\n" +
            "EVENT/1.0 200 OK\r\nContent-Length: 2\r\n\r\n{}");

        HapHttp.TryParse(bytes, out var first, out var consumed).Should().BeTrue();
        HapHttp.TryParse(bytes.AsSpan(consumed), out var second, out var rest).Should().BeTrue();

        Encoding.ASCII.GetString(first!.Body).Should().Be("{\"a\":1}");
        second!.IsEvent.Should().BeTrue();
        (consumed + rest).Should().Be(bytes.Length);
    }

    [Fact]
    public void A_chunked_response_without_its_last_chunk_is_not_parsed_yet()
    {
        var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n4\r\n{\"a\"\r\n0\r\n");

        HapHttp.TryParse(bytes, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void A_no_content_response_has_an_empty_body()
    {
        HapHttp.TryParse("HTTP/1.1 204 No Content\r\n\r\n"u8, out var message, out _).Should().BeTrue();

        message!.StatusCode.Should().Be(204);
        message.Body.Should().BeEmpty();
    }

    [Fact]
    public void Something_that_is_not_http_is_refused()
    {
        var act = () => HapHttp.TryParse("SSH-2.0-OpenSSH\r\n\r\n"u8, out _, out _);

        act.Should().Throw<HapProtocolException>();
    }

    [Fact]
    public void What_one_side_encrypts_the_other_decrypts_frame_by_frame()
    {
        var keyA = Enumerable.Repeat((byte)1, 32).ToArray();
        var keyB = Enumerable.Repeat((byte)2, 32).ToArray();
        var controller = new HapSecureChannel(writeKey: keyA, readKey: keyB);
        var accessory = new HapSecureChannel(writeKey: keyB, readKey: keyA);
        var message = Enumerable.Range(0, 2500).Select(index => (byte)(index * 7)).ToArray();

        var wire = controller.Encrypt(message);
        var received = new List<byte>();
        var offset = 0;
        var frames = 0;
        while (accessory.TryDecrypt(wire.AsSpan(offset), out var plaintext, out var consumed))
        {
            received.AddRange(plaintext);
            offset += consumed;
            frames++;
        }

        frames.Should().Be(3);
        offset.Should().Be(wire.Length);
        received.Should().Equal(message);
    }

    [Fact]
    public void A_frame_is_not_decrypted_before_it_is_complete_and_a_changed_frame_is_refused()
    {
        var key = Enumerable.Repeat((byte)9, 32).ToArray();
        var wire = new HapSecureChannel(key, key).Encrypt("hello"u8);

        new HapSecureChannel(key, key).TryDecrypt(wire.AsSpan(0, wire.Length - 1), out _, out _).Should().BeFalse();

        wire[4] ^= 0x01;
        var act = () => new HapSecureChannel(key, key).TryDecrypt(wire, out _, out _);
        act.Should().Throw<HapProtocolException>();
    }

    [Fact]
    public void A_replayed_frame_is_refused_because_the_counter_moved_on()
    {
        var key = Enumerable.Repeat((byte)9, 32).ToArray();
        var wire = new HapSecureChannel(key, key).Encrypt("hello"u8);
        var reader = new HapSecureChannel(key, key);
        reader.TryDecrypt(wire, out _, out _).Should().BeTrue();

        var act = () => reader.TryDecrypt(wire, out _, out _);

        act.Should().Throw<HapProtocolException>();
    }

    [Theory]
    [InlineData("43", "43")]
    [InlineData("00000043-0000-1000-8000-0026BB765291", "43")]
    [InlineData("000000ce-0000-1000-8000-0026bb765291", "CE")]
    [InlineData("E863F10D-079E-48FF-8F27-9C2605A29F52", "E863F10D-079E-48FF-8F27-9C2605A29F52")]
    public void Short_and_long_type_identifiers_name_the_same_type(string wire, string expected)
    {
        HapUuid.Normalize(wire).Should().Be(expected);
    }

    [Fact]
    public void A_number_is_fitted_to_the_characteristic_before_it_is_written()
    {
        var temperature = new HapCharacteristic(1, 2, "35", "float", true, true, true, 10, 38, 0.5, "celsius", null, HapValue.Null);
        var state = new HapCharacteristic(1, 3, "33", "uint8", true, true, true, 0, 3, 1, null, null, HapValue.Null);
        var level = new HapCharacteristic(1, 5, "8", "int", true, true, true, 0, 100, 40, "percentage", null, HapValue.Null);
        var on = new HapCharacteristic(1, 4, "25", "bool", true, true, true, null, null, null, null, null, HapValue.Null);

        temperature.ToWire(21.3).Should().Be(HapValue.Of(21.5));
        temperature.ToWire(50).Should().Be(HapValue.Of(38d));
        state.ToWire(1.6).Should().Be(HapValue.Of(2d));
        on.ToWire(1).Should().Be(HapValue.Of(true));
        level.ToWire(37).Should().Be(HapValue.Of(40d));
        level.ToWire(100).Should().Be(HapValue.Of(80d));
    }

    [Fact]
    public void An_attribute_database_that_is_not_one_is_refused()
    {
        var act = () => HapAccessoryDatabase.Parse("{\"accessories\":[{\"aid\":1}]}"u8);

        act.Should().Throw<HapProtocolException>();
    }
}
