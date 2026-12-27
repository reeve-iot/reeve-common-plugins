using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Plugins.TpLink.Discovery;
using Reeve.Plugins.TpLink.Protocol;

namespace Reeve.Plugins.TpLink.Tests;

public sealed class ProtocolTests
{
    private static readonly byte[] LocalSeed = [.. Enumerable.Range(0, 16).Select(value => (byte)value)];
    private static readonly byte[] RemoteSeed = [.. Enumerable.Range(16, 16).Select(value => (byte)value)];
    private static readonly TpLinkAccount Account = new("owner@example.com", "correct horse");

    [Theory]
    [InlineData(2, "9bb4f1f825fbe6577413ea2e2950c9c58a7236ada63be45c90d8b30314ca3714")]
    [InlineData(1, "daa077a53b1705639594f4b4f19a1cea")]
    public void The_account_secret_matches_the_independently_computed_one(int generation, string expected) =>
        Convert.ToHexStringLower(Account.KlapSecrets().Single(secret => secret.Generation == generation).Secret).Should().Be(expected);

    [Theory]
    [InlineData(2, -1345661523, "b45c40a43c836110f1117c64bea0339f6201e040b3f06a6e6d8e3dc9ebac489c2a6819fdd4eea25173ba247f72b2d518ea4bb5e90fb3b4ea583f6fda497fac3f")]
    [InlineData(1, 2073678884, "d7cd2e10dc203d9e4c59c7cd3433c18ebfee18c2068927e3ea3671d5265c0a63fb73ec5ba7d49981b611abf2a650ac3e2c018e5cbc0ec5e4ad7c322de045bacd")]
    public void A_sealed_message_matches_the_independently_computed_one(int generation, int number, string expected)
    {
        var session = Session(generation);

        var body = session.Seal(new JsonObject { ["method"] = "get_device_info" });

        session.Number.Should().Be(number);
        Convert.ToHexStringLower(body).Should().Be(expected);
        session.Open(body)["method"]!.GetValue<string>().Should().Be("get_device_info");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(63)]
    public void A_reply_with_one_changed_bit_is_refused(int position)
    {
        var session = Session(2);
        var body = session.Seal(new JsonObject { ["method"] = "get_device_info" });
        body[position] ^= 1;

        session.Invoking(s => s.Open(body)).Should().Throw<TpLinkDamagedReplyException>();
    }

    [Fact]
    public void The_kasa_probe_is_the_one_devices_and_other_clients_use() =>
        Convert.ToHexStringLower(DiscoveryPacket.KasaProbe).Should().Be("d0f281f88bff9af7d5ef94b6d1b4c09fec95e68fe187e8caf08bf68bf6");

    [Fact]
    public async Task An_answer_to_another_search_or_with_a_wrong_checksum_is_ignored()
    {
        await using var device = Rig.Simulate("p110");
        var ours = new DiscoveryPacket("key");
        var sender = new IPEndPoint(IPAddress.Loopback, 20002);
        var answer = device.AnswerDiscovery(ours.Probe)!;
        var damaged = answer.ToArray();
        damaged[^1] ^= 1;

        ours.ReadReply(answer, sender)!.SourceId.Should().Be(Rig.SourceOf(device));
        ours.ReadReply(damaged, sender).Should().BeNull();
        ours.ReadReply([], sender).Should().BeNull();
        new DiscoveryPacket("key").ReadReply(answer, sender).Should().BeNull();
    }

    [Theory]
    [InlineData("192.0.2.77", 24, "192.0.2.255")]
    [InlineData("192.0.2.77", 26, "192.0.2.127")]
    [InlineData("198.51.100.1", 15, "198.51.255.255")]
    public void The_broadcast_address_follows_the_prefix(string address, int prefix, string expected) =>
        DeviceScanner.DirectedBroadcast(IPAddress.Parse(address), prefix).Should().Be(IPAddress.Parse(expected));

    [Theory]
    [InlineData("""{"a":1""")]
    [InlineData("""{"a":1,"a":2}""")]
    [InlineData("[1]")]
    [InlineData("")]
    public void An_answer_that_is_not_one_json_object_is_refused(string text) =>
        FluentActions.Invoking(() => TpLinkJson.Parse(System.Text.Encoding.UTF8.GetBytes(text))).Should().Throw<TpLinkDamagedReplyException>();

    private static KlapSession Session(int generation) =>
        new("cookie", LocalSeed, RemoteSeed, Account.KlapSecrets().Single(secret => secret.Generation == generation).Secret);
}
