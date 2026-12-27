using System.Net;
using System.Net.Sockets;
using System.Text;
using AppleTvControlLibrary.Auth;
using AppleTvControlLibrary.Tlv8;
using AwesomeAssertions;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Reeve.Plugins.AppleTv.Links;
using Reeve.Plugins.AppleTv.Pairing;
using Xunit;

namespace Reeve.Plugins.AppleTv.Tests;

public sealed class AirPlayTests
{
    private sealed class LoopbackHttp : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly Task serving;

        public LoopbackHttp(params (int Code, byte[] Body)[] answers)
            : this([.. answers.Select(a => (Func<byte[], (int, byte[])>)(_ => a))])
        {
        }

        public LoopbackHttp(params Func<byte[], (int Code, byte[] Body)>[] answers)
        {
            listener.Start();
            serving = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                foreach (var answer in answers)
                {
                    var (code, body) = answer(await ReadRequestAsync(stream));
                    await stream.WriteAsync((byte[])[.. Encoding.ASCII.GetBytes($"HTTP/1.1 {code} Answer\r\nContent-Length: {body.Length}\r\n\r\n"), .. body]);
                }

                await stream.CopyToAsync(Stream.Null);
            });
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        private static async Task<byte[]> ReadRequestAsync(NetworkStream stream)
        {
            var text = new StringBuilder();
            var one = new byte[1];
            while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                await stream.ReadExactlyAsync(one);
                text.Append((char)one[0]);
            }

            var length = text.ToString().Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
            var body = new byte[length is null ? 0 : int.Parse(length.Split(':')[1])];
            await stream.ReadExactlyAsync(body);
            return body;
        }

        public async ValueTask DisposeAsync()
        {
            listener.Stop();
            await serving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static byte[] Tlv(params (TlvValue Field, byte[] Value)[] fields) =>
        Tlv8.WriteTlv(fields.Select(f => new KeyValuePair<int, byte[]>((int)f.Field, f.Value)));

    private static readonly byte[] Challenge =
        Tlv((TlvValue.SeqNo, [2]), (TlvValue.Salt, new byte[16]), (TlvValue.PublicKey, [.. Enumerable.Repeat((byte)7, 384)]));

    [Theory]
    [InlineData(200)]
    [InlineData(403)]
    public async Task A_wrong_AirPlay_PIN_is_an_authentication_failure(int code)
    {
        await using var tv = new LoopbackHttp((200, []), (200, Challenge), (code, Tlv((TlvValue.SeqNo, [4]), (TlvValue.Error, [2]))));
        await using var pairing = await new AppleTvPairer().StartAirPlayAsync("127.0.0.1", tv.Port, CancellationToken.None);

        var act = () => pairing.FinishAsync(1234, CancellationToken.None);

        await act.Should().ThrowAsync<AuthenticationException>();
    }

    [Fact]
    public async Task An_AirPlay_pairing_that_does_not_start_or_finish_says_so()
    {
        await using var off = new LoopbackHttp((500, []));
        await using var broken = new LoopbackHttp((200, []), (200, Challenge), (500, []));
        await using var pairing = await new AppleTvPairer().StartAirPlayAsync("127.0.0.1", broken.Port, CancellationToken.None);

        var start = () => new AppleTvPairer().StartAirPlayAsync("127.0.0.1", off.Port, CancellationToken.None);
        var finish = () => pairing.FinishAsync(1234, CancellationToken.None);

        await start.Should().ThrowAsync<AppleTvUnreachableException>().WithMessage("*does not start the AirPlay pairing*");
        await finish.Should().ThrowAsync<AppleTvUnreachableException>().WithMessage("*did not finish the AirPlay pairing*");
    }

    [Theory]
    [InlineData("tv-1")]
    [InlineData("tv-2")]
    public async Task Another_device_at_the_address_is_not_a_refused_AirPlay_pairing(string pairedWith)
    {
        var random = new SecureRandom();
        await using var tv = new LoopbackHttp(request =>
        {
            var (publicKey, encrypted, _) = LoopbackCompanion.ProveIdentity(
                Tlv8.ReadTlv(request)[(int)TlvValue.PublicKey], new Ed25519PrivateKeyParameters(random));
            return (200, Tlv((TlvValue.SeqNo, [2]), (TlvValue.PublicKey, publicKey), (TlvValue.EncryptedData, encrypted)));
        });
        var paired = new Ed25519PrivateKeyParameters(random);
        var credentials = new HapCredentials(
            paired.GeneratePublicKey().GetEncoded(), paired.GetEncoded(), Encoding.UTF8.GetBytes(pairedWith), [4]);

        var act = () => NowPlayingLink.OpenAsync("127.0.0.1", tv.Port, credentials, TimeSpan.FromSeconds(10), CancellationToken.None);

        await act.Should().ThrowAsync<AppleTvUnreachableException>().WithMessage("*not the Apple TV this instance is paired with*");
    }

    [Fact]
    public async Task An_AirPlay_pairing_refused_after_wrong_PINs_says_to_wait()
    {
        await using var tv = new LoopbackHttp((200, []), (200, Tlv((TlvValue.SeqNo, [2]), (TlvValue.Error, [3]))));

        var act = () => new AppleTvPairer().StartAirPlayAsync("127.0.0.1", tv.Port, CancellationToken.None);

        await act.Should().ThrowAsync<AppleTvUnreachableException>().WithMessage("*After several wrong PINs*");
    }

    [Theory]
    [InlineData(470, typeof(AppleTvPairingRefusedException))]
    [InlineData(403, typeof(AppleTvPairingRefusedException))]
    [InlineData(500, typeof(AppleTvUnreachableException))]
    public async Task Only_a_refusal_ends_the_AirPlay_pairing(int code, Type expected)
    {
        await using var tv = new LoopbackHttp((code, []));

        var act = () => NowPlayingLink.OpenAsync(
            "127.0.0.1", tv.Port, new HapCredentials([1], [2], [3], [4]), TimeSpan.FromSeconds(10), CancellationToken.None);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeOfType(expected);
    }
}
