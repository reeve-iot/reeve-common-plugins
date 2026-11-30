using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class NoiseHandshakeVectorTests
{
    private static byte[] Hex(string hex) => Convert.FromHexString(hex);

    [Fact]
    public void The_handshake_reproduces_the_cacophony_vector_for_NNpsk0_25519_ChaChaPoly_SHA256()
    {
        using var handshake = new NoiseHandshake(
            Hex("54686973206973206d7920417573747269616e20706572737065637469766521"),
            Hex("893e28b9dc6ca8d611ab664754b8ceb7bac5117349a4439a6b0569da977c464a"),
            Hex("4a6f686e2047616c74"));

        handshake.WriteMessage1(Hex("4c756477696720766f6e204d69736573")).Should().Equal(Hex(
            "ca35def5ae56cec33dc2036731ab14896bc4c75dbb07a61f879f8e3afa4c7944" +
            "79b962b8aff8485742ac32f905ba45369e2465fb59e138a93d67a0d1266b6a54"));

        handshake.ReadMessage2(Hex(
            "95ebc60d2b1fa672c1f46a8aa265ef51bfe38e7ccb39ec5be34069f144808843" +
            "d6062704d5a9c422a8e834423f8c1feada7e8d0d910a1a2cd030fb584221e3"))
            .Should().Equal(Hex("4d757272617920526f746862617264"));

        handshake.HandshakeHash.ToArray().Should().Equal(Hex("f4d03dc34495c95729ea6de9e1b59004b59733102488b3e24bc441e0be208eaf"));

        var (send, _) = handshake.Split();
        send.Encrypt([], Hex("462e20412e20486179656b"))
            .Should().Equal(Hex("e632c3763d7669067383433197a3baddf146e9e70ad4b4e9e59e0f"));
    }

    [Fact]
    public async Task The_wire_bytes_match_an_independent_implementation_of_the_ESPHome_framing()
    {
        var psk = Hex("202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f");
        var initiatorEphemeral = Hex("404142434445464748494a4b4c4d4e4f505152535455565758595a5b5c5d5e5f");
        var msg1 = Hex("79a631eede1bf9c98f12032cdeadd0e7a079398fc786b88cc846ec89af85a51adef678c192e0d78dc1d71913cdcdd4ce");
        var msg2 = Hex("675dd574ed7789310b3d2e7681f3790b466c773b1521fecf36577958371ea52f35c29c38e10564f491ff19ae70faed62");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var node = await listener.AcceptTcpClientAsync();
        var nodeStream = node.GetStream();

        var handshake = NoiseFrameTransport.HandshakeAsync(client.GetStream(), psk, CancellationToken.None, initiatorEphemeral);

        var opening = new byte[3 + 3 + 1 + msg1.Length];
        await nodeStream.ReadExactlyAsync(opening);
        opening.Should().Equal([0x01, 0x00, 0x00, 0x01, 0x00, 0x31, 0x00, .. msg1]);

        await nodeStream.WriteAsync((byte[])[0x01, 0x00, 0x1A, 0x01, .. "living-room\0"u8, .. "a4cf12ab34cd\0"u8]);
        await nodeStream.WriteAsync((byte[])[0x01, 0x00, 0x31, 0x00, .. msg2]);
        var transport = await handshake;

        transport.NodeName.Should().Be("living-room");
        transport.NodeMac.Should().Be("a4cf12ab34cd");
        await transport.WriteAsync(1, "abc"u8.ToArray(), CancellationToken.None);
        var sent = new byte[3 + 23];
        await nodeStream.ReadExactlyAsync(sent);
        sent.Should().Equal([0x01, 0x00, 0x17, .. Hex("0f6a8dc475cc495d736ae99efa4cfbff0593be28c26cdc")]);

        await nodeStream.WriteAsync((byte[])[0x01, 0x00, 0x14, .. Hex("a0132ba0d4027048c22a712c47f26ba9a5ce274e")]);
        await nodeStream.WriteAsync((byte[])[0x01, 0x00, 0x14, .. Hex("874a7e569fe39d2113063c95b13db31894722a81")]);
        var first = await transport.ReadAsync(CancellationToken.None);
        var second = await transport.ReadAsync(CancellationToken.None);

        first!.Value.Type.Should().Be(2);
        first.Value.Payload.Should().BeEmpty();
        second!.Value.Type.Should().Be(2, "the receive nonce advances once per frame");
    }
}
