using System.Net;
using System.Net.Sockets;
using System.Text;
using AppleTvControlLibrary.Auth;
using AppleTvControlLibrary.Connection;
using AppleTvControlLibrary.Crypto;
using AppleTvControlLibrary.Opack;
using AppleTvControlLibrary.Protocol;
using AppleTvControlLibrary.Tlv8;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Reeve.Plugins.AppleTv.Support;

namespace Reeve.Plugins.AppleTv.Tests;

internal sealed class LoopbackCompanion : IAsyncDisposable
{
    private static readonly SecureRandom Entropy = new();
    private static readonly byte[] Identifier = "tv-1"u8.ToArray();

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly Ed25519PrivateKeyParameters identity = new(Entropy);
    private readonly Ed25519PrivateKeyParameters controller = new(Entropy);
    private readonly CompanionConnection connection = new();
    private readonly List<string> received = [];
    private readonly Task serving;
    private NetworkStream? stream;
    private byte[] shared = [];

    public LoopbackCompanion()
    {
        listener.Start();
        connection.FrameReceived += (_, type, data) => Answer(type, (Dictionary<object, object?>)Opack.Unpack(data, out int _)!);
        serving = Task.Run(ServeAsync);
    }

    public const string Host = "127.0.0.1";

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    public HapCredentials Credentials => new(identity.GeneratePublicKey().GetEncoded(), controller.GetEncoded(), Identifier, "client"u8.ToArray());

    public bool Refuses { get; init; }

    public string? RefusedCommand { get; init; }

    public string? UnansweredCommand { get; init; }

    public bool AnswersPairing { get; init; } = true;

    public bool ListsApps { get; init; } = true;

    public long Capabilities { get; init; } = (long)MediaControlCapabilities.Volume;

    public double Volume { get; set; } = 0.25;

    public IReadOnlyList<string> Received
    {
        get { lock (received) return [.. received]; }
    }

    private readonly Signal arrived = new();

    public Task UntilReceivedAsync(int count) => arrived.UntilAsync(() => Received.Count >= count, $"{count} received commands");

    private async Task ServeAsync()
    {
        using var client = await listener.AcceptTcpClientAsync();
        stream = client.GetStream();
        var buffer = new byte[4096];
        while (await stream.ReadAsync(buffer) is > 0 and var read) connection.ReceiveData(buffer[..read]);
    }

    private void Send(FrameType type, Dictionary<string, object?> message) =>
        stream!.Write(connection.BuildFrame(type, Opack.Pack(message)));

    public void Push(string name, Dictionary<string, object?> content) =>
        Send(FrameType.E_OPACK, new() { ["_i"] = name, ["_x"] = 1L, ["_t"] = 1, ["_c"] = content });

    public void Drop() => stream!.Socket.Close();

    private void Answer(FrameType type, Dictionary<object, object?> message)
    {
        if (type is FrameType.PS_Start && !AnswersPairing) Drop();
        else if (type is FrameType.PS_Start or FrameType.PS_Next) Pair(Tlv8.ReadTlv((byte[])message["_pd"]!));
        else if (type is FrameType.PV_Start or FrameType.PV_Next) Verify(Tlv8.ReadTlv((byte[])message["_pd"]!));
        else Serve((string)message["_i"]!, message);
    }

    private void SendTlv(FrameType type, params (TlvValue Field, byte[] Value)[] fields) =>
        Send(type, new() { ["_pd"] = Tlv8.WriteTlv(fields.Select(f => new KeyValuePair<int, byte[]>((int)f.Field, f.Value))) });

    private void Pair(Dictionary<int, byte[]> request)
    {
        if (request[(int)TlvValue.SeqNo][0] == 1 && !Refuses)
            SendTlv(FrameType.PS_Next, (TlvValue.SeqNo, [2]), (TlvValue.Salt, new byte[16]), (TlvValue.PublicKey, [.. Enumerable.Repeat((byte)7, 384)]));
        else
            SendTlv(FrameType.PS_Next, (TlvValue.SeqNo, [4]), (TlvValue.Error, [2]));
    }

    private void Verify(Dictionary<int, byte[]> request)
    {
        if (request[(int)TlvValue.SeqNo][0] == 3)
        {
            if (Refuses)
            {
                SendTlv(FrameType.PV_Next, (TlvValue.SeqNo, [4]), (TlvValue.Error, [2]));
                return;
            }

            SendTlv(FrameType.PV_Next, (TlvValue.SeqNo, [4]));
            connection.EnableEncryption(
                SrpAuthHandler.HkdfExpand("", CompanionProtocol.SRP_INPUT_INFO, shared), SrpAuthHandler.HkdfExpand("", CompanionProtocol.SRP_OUTPUT_INFO, shared));
            return;
        }

        (var publicKey, var encrypted, shared) = ProveIdentity(request[(int)TlvValue.PublicKey], identity);
        SendTlv(FrameType.PV_Next, (TlvValue.SeqNo, [2]), (TlvValue.PublicKey, publicKey), (TlvValue.EncryptedData, encrypted));
    }

    public static (byte[] PublicKey, byte[] Encrypted, byte[] Shared) ProveIdentity(byte[] peer, Ed25519PrivateKeyParameters identity)
    {
        var ephemeral = new X25519PrivateKeyParameters(Entropy);
        var publicKey = ephemeral.GeneratePublicKey().GetEncoded();
        var agreement = new X25519Agreement();
        agreement.Init(ephemeral);
        var shared = new byte[agreement.AgreementSize];
        agreement.CalculateAgreement(new X25519PublicKeyParameters(peer, 0), shared, 0);

        var signer = new Ed25519Signer();
        signer.Init(true, identity);
        signer.BlockUpdate([.. publicKey, .. Identifier, .. peer], 0, publicKey.Length + Identifier.Length + peer.Length);
        var proof = Tlv8.WriteTlv([new((int)TlvValue.Identifier, Identifier), new((int)TlvValue.Signature, signer.GenerateSignature())]);
        var key = SrpAuthHandler.HkdfExpand("Pair-Verify-Encrypt-Salt", "Pair-Verify-Encrypt-Info", shared);
        return (publicKey, new Chacha20Cipher8ByteNonce(key, key).Encrypt(proof, Encoding.UTF8.GetBytes("PV-Msg02")), shared);
    }

    private void Serve(string name, Dictionary<object, object?> message)
    {
        var content = message["_c"] as Dictionary<object, object?> ?? [];
        if (name == "_interest")
        {
            if (((IEnumerable<object?>)content["_regEvents"]!).Contains("_iMC")) Push("_iMC", new() { ["_mcF"] = Capabilities });
            return;
        }

        if (name is "_hidC" or "_launchApp" or "_mcc")
        {
            lock (received) received.Add($"{name} {string.Join(' ', content.Select(c => $"{c.Key}={Plain(c.Value)}"))}");
            arrived.Raise();
        }

        if (name == UnansweredCommand) return;
        var answer = new Dictionary<string, object?> { ["_i"] = name, ["_x"] = message["_x"], ["_t"] = 3 };
        if (name == RefusedCommand || (name == "FetchLaunchableApplicationsEvent" && !ListsApps)) answer["_em"] = "No request handler";
        else answer["_c"] = ContentOf(name);
        Send(FrameType.E_OPACK, answer);
    }

    private Dictionary<string, object?> ContentOf(string name) => name switch
    {
        "_sessionStart" => new() { ["_sid"] = 5L },
        "FetchAttentionState" => new() { ["state"] = 3L },
        "FetchLaunchableApplicationsEvent" => new() { ["com.netflix.Netflix"] = "Netflix" },
        "_mcc" => new() { ["_vol"] = Volume },
        _ => [],
    };

    private static object? Plain(object? value) => value is SizedInteger number ? number.Value : value;

    public async ValueTask DisposeAsync()
    {
        listener.Stop();
        stream?.Socket.Close();
        await serving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
