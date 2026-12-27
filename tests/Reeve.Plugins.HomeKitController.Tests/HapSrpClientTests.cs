using System.Numerics;
using System.Security.Cryptography;
using AwesomeAssertions;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Tests;

public sealed class HapSrpClientTests
{
    private const string Salt = "101112131415161718191a1b1c1d1e1f";
    private const string ClientPrivateKey = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20";

    private const string ServerPublicKey =
        "3423d892d936b53b297b7edd456a7ec93c98a2796b265dee6a720b18fc3832e819b3018249b795d2e8572a8092a3423f" +
        "11572d55d480c314a92b1c3e66c55b6bbc44f028d821a6d90325c2571edc26f89edfb0e584bef3ea421e372f450f6879" +
        "4731e73d0a8ab9571655e4776f22e9603cf15ad4c905047a04f0d5f1b32a37ba68bb4d5aaab48ff487c77f8608739ee3" +
        "cb70b2c6c37b62160a278edfc5e4a235317f7af1637f678b777f2963d4b5ef5943bc5809b44b22516c5cb4b197363536" +
        "49825cc7842f1234db38f5d3dd8f65b181c5e70d48ffeffffe906655902fc66873a2ad2db3ccaf4dcfacb8f20a7a2e90" +
        "3948e6d757c891b443e93d3c0cbfc9ab3a8e42be46688fa832190170077f8270b9b7b435418c3674c32b76fc5d2ab140" +
        "9c12e5618547cb442ffea4c988a144368eae8ec89ecbc3fc2f4bdcc2d979788e4dd9246cf6d240b1fca051045ece4129" +
        "1b570cbc2c4b62c77e430b47fc88223c93dcd7adc7019ebff15fc8c50886fbdc4c18159c448d2b6c587e349d90eed856";

    private const string ExpectedClientPublicKey =
        "bc0e7cf5dc3babf67dcedbb3b140aacc6cac43f4336b43bbd5de48d6ea7c8eda66924e354255225bccad9debe21182e6" +
        "bb050f3ff3e6cfbb62c229379968c70ca436ad649a0b051373184215eef046f6f1f2256838f958581f6c7b2b85fa4afe" +
        "326a0e8a951d4489305331aff88a136fd8d108bcc95fceb7e557c889c828bd23fb0702f053e1ca6470fb3c76bce4843f" +
        "c005c7ea675740f8550212656cfc8919d9db805a434a68229e0d9dfe43fc16dc680a5ce74b77cf374353b05759bc1da3" +
        "a9dabde30a4209381c87ca83d9483abdf66b86f9b1cbda9ad82c62712b87ce6fb7069b8fc8df344261821a06d0dc5106" +
        "af76d4245f3f7737a94dbc484b415555dc401842d3011204553ba9f611b02bc38de26eba1a76bf8350205a62c436ba1c" +
        "3c7c69d59318bd107fd1c1f5d846b3142e85a5d49e522655e020ed1bfe1e186cf923bf328f0b9b4c6a8aa3266ed9125b" +
        "b98d63827110713be7803122ee4603c54ea31863ce4b10aff31f9073cf63b94733b4f066e72d4ec35687047d5d0db160";

    private const string ExpectedSessionKey =
        "137b28af036dd906d6bb02ea522f3436b3672a9e55fb81a6c255bff33ac749dedc55642e1aab0b68d1b1ef369f170b49" +
        "a5c7a348990d756a040d47bb829ca7ed";

    private const string ExpectedClientProof =
        "6b66dda6b75cccbe8b79181d051eed65fb924cfebaae5361eda20c1aa7bef0de668ba5a3f39f485b1f39063d80432a58" +
        "1d3c141b29cf0b3f96319495d097f496";

    private const string ServerProof =
        "03e98b9bc6b07b3fac144d7c4283bc56ce5882ce08e1fc52b198a21d0e5a1c34ed39bc9f89c379eb526a86221198aae2" +
        "c4bb20d09da5016a8f485471774bf820";

    private static HapSrpClient Client(string setupCode = "031-45-154") =>
        new("Pair-Setup", setupCode, () => Convert.FromHexString(ClientPrivateKey));

    [Fact]
    public void The_exchange_matches_the_one_aiohomekit_computes_for_the_same_inputs()
    {
        var client = Client();

        var proof = client.ComputeProof(Convert.FromHexString(Salt), Convert.FromHexString(ServerPublicKey));

        Convert.ToHexStringLower(client.PublicKey).Should().Be(ExpectedClientPublicKey);
        Convert.ToHexStringLower(proof).Should().Be(ExpectedClientProof);
        Convert.ToHexStringLower(client.SessionKey).Should().Be(ExpectedSessionKey);
        client.VerifyServerProof(Convert.FromHexString(ServerProof)).Should().BeTrue();
    }

    [Fact]
    public void Another_setup_code_gives_another_proof_and_the_server_proof_no_longer_verifies()
    {
        var client = Client("031-45-155");

        var proof = client.ComputeProof(Convert.FromHexString(Salt), Convert.FromHexString(ServerPublicKey));

        Convert.ToHexStringLower(proof).Should().NotBe(ExpectedClientProof);
        client.VerifyServerProof(Convert.FromHexString(ServerProof)).Should().BeFalse();
    }

    [Fact]
    public void A_server_key_that_is_a_multiple_of_the_modulus_is_refused()
    {
        var act = () => Client().ComputeProof(Convert.FromHexString(Salt), new byte[HapSrpClient.GroupSize]);

        act.Should().Throw<HapProtocolException>();
    }

    [Fact]
    public void Keys_whose_leading_zero_byte_accessories_hash_differently_are_drawn_again()
    {
        var drawn = new Queue<string>(
        [
            "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e2065",
            "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1fd6",
            ClientPrivateKey,
        ]);
        var client = new HapSrpClient("Pair-Setup", "031-45-154", () => Convert.FromHexString(drawn.Dequeue()));

        var proof = client.ComputeProof(Convert.FromHexString(Salt), Convert.FromHexString(ServerPublicKey));

        drawn.Should().BeEmpty();
        Convert.ToHexStringLower(proof).Should().Be(ExpectedClientProof);
    }

    [Fact]
    public void A_server_key_longer_than_the_group_is_refused()
    {
        var act = () => Client().ComputeProof(Convert.FromHexString(Salt), [1, .. Convert.FromHexString(ServerPublicKey)]);

        act.Should().Throw<HapProtocolException>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public void A_server_key_that_forces_the_shared_secret_is_refused(int offset)
    {
        var modulus = ScriptedAccessory.Modulus;
        var generator = new byte[HapSrpClient.GroupSize];
        generator[^1] = 5;
        var secret = Number(SHA512.HashData([.. Convert.FromHexString(Salt), .. SHA512.HashData("Pair-Setup:031-45-154"u8)]));
        var multiplier = Number(SHA512.HashData([.. modulus.ToByteArray(isUnsigned: true, isBigEndian: true), .. generator]));
        var forced = ((multiplier * BigInteger.ModPow(5, secret, modulus)) + offset) % modulus;

        var act = () => Client().ComputeProof(Convert.FromHexString(Salt), forced.ToByteArray(isUnsigned: true, isBigEndian: true));

        act.Should().Throw<HapProtocolException>().WithMessage("*invalid SRP public key*");
    }

    [Fact]
    public void Drawing_a_usable_key_is_given_up_after_a_bounded_number_of_tries()
    {
        var draws = 0;
        var client = new HapSrpClient("Pair-Setup", "031-45-154", () =>
        {
            draws++;
            return Convert.FromHexString("0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e2065");
        });

        var act = () => client.ComputeProof(Convert.FromHexString(Salt), Convert.FromHexString(ServerPublicKey));

        act.Should().Throw<HapProtocolException>();
        draws.Should().BeInRange(2, 100);
    }

    private static BigInteger Number(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: true);
}
