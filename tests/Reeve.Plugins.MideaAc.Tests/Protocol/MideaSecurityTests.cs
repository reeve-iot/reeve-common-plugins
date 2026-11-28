using System.Security.Cryptography;
using FluentAssertions;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Tests.Protocol;

public class MideaSecurityTests
{
    private const string ExpectedCommandBodyKeyHex = "6A92EF406BAD2F0359BAAD994171EA6D";

    [Fact]
    public void The_fixed_command_body_key_is_md5_of_the_published_sign_key()
    {
        var probe = MideaSecurity.EncryptCommandBody(new byte[16]);

        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString(ExpectedCommandBodyKeyHex);
        aes.EncryptEcb(new byte[16], PaddingMode.PKCS7).Should().Equal(probe);
    }

    [Theory]
    [MemberData(nameof(GoldenVectors.PacketHexes), MemberType = typeof(GoldenVectors))]
    public void Every_captured_packet_body_decrypts_to_a_captured_plaintext_frame(string hex)
    {
        var knownFrames = GoldenVectors.PlaintextFrames.Select(v => v.Hex.ToLowerInvariant()).ToHashSet();
        var packet = Convert.FromHexString(hex);

        var plain = MideaSecurity.DecryptCommandBody(EncryptedBodyOf(packet));

        knownFrames.Should().Contain(Convert.ToHexString(plain).ToLowerInvariant());
    }

    [Theory]
    [MemberData(nameof(GoldenVectors.PacketHexes), MemberType = typeof(GoldenVectors))]
    public void Re_encrypting_a_captured_body_reproduces_the_captured_ciphertext(string hex)
    {
        var body = EncryptedBodyOf(Convert.FromHexString(hex));

        var round = MideaSecurity.EncryptCommandBody(MideaSecurity.DecryptCommandBody(body));

        round.Should().Equal(body);
    }


    [Fact]
    public void A_packet_with_one_flipped_byte_fails_its_signature()
    {
        var packet = GoldenVectors.Packets[0].Bytes;
        packet[45] ^= 0x01;

        MideaSecurity.VerifyPacketSignature(packet).Should().BeFalse();
    }

    [Fact]
    public void A_packet_shorter_than_its_signature_is_rejected_rather_than_indexed_out_of_range()
    {
        MideaSecurity.VerifyPacketSignature(new byte[8]).Should().BeFalse();
    }

    [Fact]
    public void Session_encryption_round_trips()
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var plain = RandomNumberGenerator.GetBytes(48);

        MideaSecurity.DecryptSession(key, MideaSecurity.EncryptSession(key, plain)).Should().Equal(plain);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(31)]
    public void Session_encryption_refuses_data_that_is_not_block_aligned(int length)
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);

        var act = () => MideaSecurity.EncryptSession(key, new byte[length]);

        act.Should().Throw<ArgumentException>().WithMessage("*16-byte AES block*");
    }

    [Theory]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(64)]
    public void Session_encryption_refuses_a_key_that_is_not_256_bit(int keyLength)
    {
        var act = () => MideaSecurity.EncryptSession(new byte[keyLength], new byte[16]);

        act.Should().Throw<ArgumentException>().WithMessage("*AES-256*");
    }


    [Fact]
    public void Session_key_derivation_recovers_plain_xor_key_from_a_well_formed_handshake_reply()
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var plain = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var reply = BuildHandshakeReply(plain, key);

        var sessionKey = MideaSecurity.DeriveSessionKey(reply, key);

        sessionKey.Should().Equal(Xor(plain, key));
        sessionKey.Should().NotEqual(plain, "the session key is not the decrypted block itself");
        sessionKey.Should().NotEqual(key, "the session key is not the configured key either");
    }

    [Fact]
    public void A_flipped_signature_byte_makes_derivation_fail_as_an_authentication_error()
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var reply = BuildHandshakeReply(RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength), key);
        reply[40] ^= 0x01;

        var act = () => MideaSecurity.DeriveSessionKey(reply, key);

        act.Should().Throw<MideaAuthenticationException>().WithMessage("*signature does not match*");
    }

    [Fact]
    public void A_flipped_ciphertext_byte_makes_derivation_fail_rather_than_yield_a_plausible_key()
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var reply = BuildHandshakeReply(RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength), key);
        reply[5] ^= 0x01;

        var act = () => MideaSecurity.DeriveSessionKey(reply, key);

        act.Should().Throw<MideaAuthenticationException>();
    }

    [Fact]
    public void Deriving_with_the_wrong_key_is_an_authentication_error_not_a_silent_wrong_key()
    {
        var realKey = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var reply = BuildHandshakeReply(RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength), realKey);

        var act = () => MideaSecurity.DeriveSessionKey(reply, RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength));

        act.Should().Throw<MideaAuthenticationException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(63)]
    [InlineData(65)]
    public void A_handshake_reply_of_the_wrong_length_is_an_authentication_error(int length)
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);

        var act = () => MideaSecurity.DeriveSessionKey(new byte[length], key);

        act.Should().Throw<MideaAuthenticationException>().WithMessage("*rejected*");
    }

    [Fact]
    public void The_authentication_failure_message_never_carries_the_key_material()
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var reply = BuildHandshakeReply(RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength), key);
        reply[40] ^= 0x01;

        var message = Record.Exception(() => MideaSecurity.DeriveSessionKey(reply, key))!.Message;

        message.Should().NotContain(Convert.ToHexString(key), "this message reaches an admin UI");
        message.Should().NotContain(Convert.ToHexString(key).ToLowerInvariant());
    }

    [SkippableFact]
    public void Real_device_handshake_derives_a_session_key()
    {
        var token = Environment.GetEnvironmentVariable("MIDEA_TEST_TOKEN");
        var key = Environment.GetEnvironmentVariable("MIDEA_TEST_KEY");
        var replyHex = Environment.GetEnvironmentVariable("MIDEA_TEST_HANDSHAKE_REPLY");

        Skip.If(string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(replyHex),
            "Set MIDEA_TEST_TOKEN, MIDEA_TEST_KEY and MIDEA_TEST_HANDSHAKE_REPLY to verify against a real capture.");

        var sessionKey = MideaSecurity.DeriveSessionKey(
            Convert.FromHexString(replyHex!),
            Convert.FromHexString(key!));

        sessionKey.Should().HaveCount(MideaSecurity.SessionKeyLength);
    }

    private static byte[] BuildHandshakeReply(byte[] plain, byte[] key)
    {
        var reply = new byte[MideaSecurity.HandshakeResponseLength];
        MideaSecurity.EncryptSession(key, plain).CopyTo(reply, 0);
        SHA256.HashData(plain).CopyTo(reply, MideaSecurity.SessionKeyLength);
        return reply;
    }

    private static byte[] Xor(byte[] a, byte[] b) =>
        a.Zip(b, (x, y) => (byte)(x ^ y)).ToArray();

    private static byte[] EncryptedBodyOf(byte[] packet) =>
        packet[40..^MideaSecurity.PacketSignatureLength];
}
