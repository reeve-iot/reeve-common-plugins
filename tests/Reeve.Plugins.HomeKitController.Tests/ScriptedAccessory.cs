using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Tests;

internal enum Forgery
{
    None,
    ServerProof,
    SetupSignature,
    VerifySignature,
    Identity,
}

internal enum KeyAnswer
{
    Confirm,
    Refuse,
    HangUp,
}

internal sealed record AccessoryRequest(string Method, string Target, byte[] Body);

internal sealed class ScriptedAccessory : IAsyncDisposable
{
    public const string PairingId = "AA:BB:CC:DD:EE:FF";
    public const string SetupCode = "031-45-154";

    internal static readonly BigInteger Modulus = new(
        Convert.FromHexString(
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B" +
            "302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE6" +
            "49286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D" +
            "670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF695581718" +
            "3995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7D" +
            "B3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
            "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF"),
        isUnsigned: true, isBigEndian: true);

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stopping = new();
    private readonly Forgery forgery;
    private readonly Channel<AccessoryRequest> requests = Channel.CreateUnbounded<AccessoryRequest>();
    private readonly Channel<byte[]> outgoing = Channel.CreateUnbounded<byte[]>();
    private readonly Task serving;

    private byte[] controllerKey;
    private TcpClient? connection;

    public ScriptedAccessory(Forgery forgery = Forgery.None)
    {
        this.forgery = forgery;
        (PrivateKey, PublicKey) = HapCrypto.GenerateSigningKey();
        var controller = HapCrypto.GenerateSigningKey();
        controllerKey = controller.PublicKey;
        Pairing = new HapPairing(PairingId, PublicKey, "controller-1", controller.PrivateKey, controller.PublicKey);
        listener.Start();
        serving = Task.Run(ServeAsync);
    }

    public HapEndpoint Endpoint => new(IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port);

    public HapPairing Pairing { get; }

    public byte? SetupMethod { get; private set; }

    public KeyAnswer KeyAnswer { get; init; }

    public bool RefusesUnpaired { get; init; }

    public Action? KeysReceived { get; set; }

    public int ReceivedKeys { get; private set; }

    public ChannelReader<AccessoryRequest> Requests => requests.Reader;

    private byte[] PrivateKey { get; }

    private byte[] PublicKey { get; }

    public void Reply(string head, string body = "") =>
        outgoing.Writer.TryWrite(Encoding.ASCII.GetBytes(
            $"{head}\r\nContent-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n{body}"));

    public void ReplyTlv(Tlv8 message)
    {
        var body = message.Encode();
        outgoing.Writer.TryWrite(HapCrypto.Concat(
            Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n"), body));
    }

    public void HangUp() => connection?.Close();

    public void ForgetController() => controllerKey = HapCrypto.GenerateSigningKey().PublicKey;

    public void Garble() => outgoing.Writer.TryWrite([]);

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        listener.Stop();
        await serving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        stopping.Dispose();
    }

    private async Task ServeAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(stopping.Token);
            connection = client;
            try
            {
                await ServeConnectionAsync(client.GetStream());
            }
            catch (Exception ex) when (ex is IOException or HapProtocolException or ObjectDisposedException)
            {
            }
        }
    }

    private async Task ServeConnectionAsync(NetworkStream stream)
    {
        var first = await ReadPlainAsync(stream);
        if (first.Target == "/pair-setup")
        {
            await PairSetupAsync(stream, first);
            return;
        }

        var channel = await PairVerifyAsync(stream, first);
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        var sending = SendAsync(stream, channel, over.Token);
        try
        {
            await ReceiveAsync(stream, channel);
        }
        finally
        {
            await over.CancelAsync();
            await sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task SendAsync(NetworkStream stream, HapSecureChannel channel, CancellationToken cancellationToken)
    {
        await foreach (var message in outgoing.Reader.ReadAllAsync(cancellationToken))
        {
            var frame = channel.Encrypt(message);
            if (message.Length == 0)
            {
                frame[^1] ^= 1;
            }

            await stream.WriteAsync(frame, cancellationToken);
        }
    }

    private async Task ReceiveAsync(NetworkStream stream, HapSecureChannel channel)
    {
        var raw = new List<byte>();
        var plain = new List<byte>();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, stopping.Token)) > 0)
        {
            raw.AddRange(buffer.AsSpan(0, read));
            while (channel.TryDecrypt(raw.ToArray(), out var decrypted, out var consumed))
            {
                raw.RemoveRange(0, consumed);
                plain.AddRange(decrypted);
            }

            while (TryTake(plain) is { } request)
            {
                requests.Writer.TryWrite(request);
            }
        }
    }

    private async Task PairSetupAsync(NetworkStream stream, AccessoryRequest first)
    {
        SetupMethod = Tlv8.Decode(first.Body).GetByte(TlvType.Method);
        var salt = RandomNumberGenerator.GetBytes(16);
        var secret = Number(SHA512.HashData([.. salt, .. SHA512.HashData(Encoding.ASCII.GetBytes($"Pair-Setup:{SetupCode}"))]));
        var verifier = BigInteger.ModPow(5, secret, Modulus);
        var ownPrivate = Number(RandomNumberGenerator.GetBytes(32));
        var multiplier = Number(SHA512.HashData([.. Pad(Modulus), .. Pad(5)]));
        var ownPublic = Pad(((multiplier * verifier) + BigInteger.ModPow(5, ownPrivate, Modulus)) % Modulus);
        await WriteTlvAsync(stream, new Tlv8().Add(TlvType.State, 2).Add(TlvType.Salt, salt).Add(TlvType.PublicKey, ownPublic));

        var proofRequest = Tlv8.Decode((await ReadPlainAsync(stream)).Body);
        var peerPublic = proofRequest.Get(TlvType.PublicKey)!;
        var scramble = Number(SHA512.HashData([.. peerPublic, .. ownPublic]));
        var shared = BigInteger.ModPow(Number(peerPublic) * BigInteger.ModPow(verifier, scramble, Modulus), ownPrivate, Modulus);
        var session = SHA512.HashData(shared.ToByteArray(isUnsigned: true, isBigEndian: true));
        var serverProof = SHA512.HashData([.. peerPublic, .. proofRequest.Get(TlvType.Proof)!, .. session]);
        await WriteTlvAsync(stream, new Tlv8().Add(TlvType.State, 4).Add(TlvType.Proof, Forge(serverProof, Forgery.ServerProof)));

        var exchangeKey = HapCrypto.DeriveKey(session, "Pair-Setup-Encrypt-Salt", "Pair-Setup-Encrypt-Info");
        var exchange = Tlv8.Decode((await ReadPlainAsync(stream)).Body);
        var controller = Tlv8.Decode(HapCrypto.Open(exchangeKey, "PS-Msg05", exchange.Get(TlvType.EncryptedData)!));
        ReceivedKeys++;
        KeysReceived?.Invoke();
        if (KeyAnswer == KeyAnswer.Refuse)
        {
            await WriteTlvAsync(stream, new Tlv8().Add(TlvType.State, 6).Add(TlvType.Error, (byte)HapPairingError.MaxPeers));
            return;
        }

        controllerKey = controller.Get(TlvType.PublicKey)!;
        if (KeyAnswer == KeyAnswer.HangUp)
        {
            return;
        }

        var id = Encoding.UTF8.GetBytes(PairingId);
        var signed = HapCrypto.Concat(
            HapCrypto.DeriveKey(session, "Pair-Setup-Accessory-Sign-Salt", "Pair-Setup-Accessory-Sign-Info"), id, PublicKey);
        var inner = new Tlv8().Add(TlvType.Identifier, id).Add(TlvType.PublicKey, PublicKey)
            .Add(TlvType.Signature, Forge(HapCrypto.Sign(PrivateKey, signed), Forgery.SetupSignature));
        await WriteTlvAsync(stream, new Tlv8().Add(TlvType.State, 6)
            .Add(TlvType.EncryptedData, HapCrypto.Seal(exchangeKey, "PS-Msg06", inner.Encode())));
    }

    private async Task<HapSecureChannel> PairVerifyAsync(NetworkStream stream, AccessoryRequest first)
    {
        if (RefusesUnpaired)
        {
            await WriteTlvAsync(stream, new Tlv8().Add(TlvType.State, 2).Add(TlvType.Error, (byte)HapPairingError.Authentication));
            throw new IOException("An unpaired accessory opens no session.");
        }

        var peerPublic = Tlv8.Decode(first.Body).Get(TlvType.PublicKey)!;
        var (sessionPrivate, sessionPublic) = HapCrypto.GenerateExchangeKey();
        var shared = HapCrypto.Agree(sessionPrivate, peerPublic);
        var verifyKey = HapCrypto.DeriveKey(shared, "Pair-Verify-Encrypt-Salt", "Pair-Verify-Encrypt-Info");
        var id = Encoding.UTF8.GetBytes(forgery == Forgery.Identity ? "11:22:33:44:55:66" : PairingId);
        var signature = HapCrypto.Sign(PrivateKey, HapCrypto.Concat(sessionPublic, id, peerPublic));
        var inner = new Tlv8().Add(TlvType.Identifier, id).Add(TlvType.Signature, Forge(signature, Forgery.VerifySignature));
        await WriteTlvAsync(stream, new Tlv8().Add(TlvType.State, 2).Add(TlvType.PublicKey, sessionPublic)
            .Add(TlvType.EncryptedData, HapCrypto.Seal(verifyKey, "PV-Msg02", inner.Encode())));

        var finish = Tlv8.Decode((await ReadPlainAsync(stream)).Body);
        var controller = Tlv8.Decode(HapCrypto.Open(verifyKey, "PV-Msg03", finish.Get(TlvType.EncryptedData)!));
        var known = HapCrypto.Verify(controllerKey,
            HapCrypto.Concat(peerPublic, controller.Get(TlvType.Identifier)!, sessionPublic), controller.Get(TlvType.Signature)!);
        var answer = new Tlv8().Add(TlvType.State, 4);
        await WriteTlvAsync(stream, known ? answer : answer.Add(TlvType.Error, (byte)HapPairingError.Authentication));
        return new HapSecureChannel(
            writeKey: HapCrypto.DeriveKey(shared, "Control-Salt", "Control-Read-Encryption-Key"),
            readKey: HapCrypto.DeriveKey(shared, "Control-Salt", "Control-Write-Encryption-Key"));
    }

    private byte[] Forge(byte[] value, Forgery when)
    {
        if (forgery == when)
        {
            value[10] ^= 1;
        }

        return value;
    }

    private Task WriteTlvAsync(NetworkStream stream, Tlv8 message)
    {
        var body = message.Encode();
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");
        return stream.WriteAsync(HapCrypto.Concat(head, body), stopping.Token).AsTask();
    }

    private async Task<AccessoryRequest> ReadPlainAsync(NetworkStream stream)
    {
        var received = new List<byte>();
        var buffer = new byte[4096];
        while (true)
        {
            if (TryTake(received) is { } request)
            {
                return request;
            }

            var read = await stream.ReadAsync(buffer, stopping.Token);
            if (read == 0)
            {
                throw new IOException("The controller closed the connection.");
            }

            received.AddRange(buffer.AsSpan(0, read));
        }
    }

    private static AccessoryRequest? TryTake(List<byte> received)
    {
        var text = Encoding.Latin1.GetString(received.ToArray());
        var headEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (headEnd < 0)
        {
            return null;
        }

        var lines = text[..headEnd].Split("\r\n");
        var lengthLine = lines.FirstOrDefault(line => line.StartsWith("Content-Length: ", StringComparison.Ordinal));
        var length = lengthLine is null ? 0 : int.Parse(lengthLine["Content-Length: ".Length..], CultureInfo.InvariantCulture);
        var bodyStart = headEnd + 4;
        if (received.Count < bodyStart + length)
        {
            return null;
        }

        var start = lines[0].Split(' ');
        var request = new AccessoryRequest(start[0], start[1], received.GetRange(bodyStart, length).ToArray());
        received.RemoveRange(0, bodyStart + length);
        return request;
    }

    private static BigInteger Number(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: true);

    private static byte[] Pad(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        return [.. new byte[HapSrpClient.GroupSize - bytes.Length], .. bytes];
    }
}
