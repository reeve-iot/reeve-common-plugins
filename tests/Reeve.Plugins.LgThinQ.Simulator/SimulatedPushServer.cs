using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Reeve.Plugins.LgThinQ.Simulator;

public sealed class SimulatedPushServer : IAsyncDisposable
{
    private static readonly X509Certificate2 Authority = CreateAuthority();
    private static readonly X509Certificate2 Identity = CreateIdentity();

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stopping = new();
    private readonly Task accepting;
    private readonly Lock gate = new();
    private readonly HashSet<string> sessions = [];
    private readonly List<string> backlog = [];
    private SslStream? subscriber;
    private TcpClient? connection;
    private ushort nextPacket;

    public SimulatedPushServer()
    {
        listener.Start();
        accepting = Task.Run(AcceptAsync, CancellationToken.None);
    }

    public event Action? Changed;

    public string Topic { get; } = "app/clients/simulated/push";

    public string Host { get; set; } = "localhost";

    public string Address => $"mqtts://{Host}:{((IPEndPoint)listener.LocalEndpoint).Port}";

    public string? ConnectedClient { get; private set; }

    public int Connections { get; private set; }

    public int Acknowledged { get; private set; }

    public bool RefuseConnections { get; set; }

    public bool DropAfterSubscribing { get; set; }

    public static bool Trusts(X509Certificate? certificate)
    {
        if (certificate is null)
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(Authority);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        using var copy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return chain.Build(copy);
    }

    public async Task PublishAsync(string payload)
    {
        SslStream? target;
        lock (gate)
        {
            target = subscriber;
            if (target is null)
            {
                backlog.Add(payload);
                return;
            }
        }

        await DeliverAsync(target, payload);
    }

    public void ForgetSessions()
    {
        lock (gate)
        {
            sessions.Clear();
            backlog.Clear();
        }
    }

    public void DropConnection()
    {
        lock (gate)
        {
            subscriber = null;
            ConnectedClient = null;
            connection?.Close();
            connection = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        listener.Stop();
        DropConnection();
        await accepting;
        stopping.Dispose();
    }

    internal static string IssueCertificate(string signingRequest)
    {
        var request = CertificateRequest.LoadSigningRequest(
            Convert.FromBase64String(signingRequest), HashAlgorithmName.SHA256, signerSignaturePadding: RSASignaturePadding.Pkcs1);
        using var issued = Sign(request);
        return issued.ExportCertificatePem();
    }

    private static X509Certificate2 CreateAuthority()
    {
        var request = new CertificateRequest(
            "CN=Simulated ThinQ CA", RSA.Create(2048), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static X509Certificate2 CreateIdentity()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        using var signed = Sign(request);
        return signed.CopyWithPrivateKey(key);
    }

    private static X509Certificate2 Sign(CertificateRequest request) =>
        request.Create(Authority, Authority.NotBefore, Authority.NotAfter, RandomNumberGenerator.GetBytes(8));

    private async Task AcceptAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(stopping.Token);
                _ = Task.Run(() => ServeAsync(client), CancellationToken.None);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var owned = client;
        await using var stream = new SslStream(client.GetStream());
        try
        {
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = Identity,
                ClientCertificateRequired = true,
                RemoteCertificateValidationCallback = (_, certificate, _, _) => Trusts(certificate),
            }, stopping.Token);
            while (await ReadPacketAsync(stream) is var (kind, body))
            {
                await AnswerAsync(client, stream, kind, body);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or System.Security.Authentication.AuthenticationException or EndOfStreamException)
        {
            lock (gate)
            {
                if (ReferenceEquals(subscriber, stream))
                {
                    subscriber = null;
                    ConnectedClient = null;
                }
            }
        }

        Changed?.Invoke();
    }

    private async Task AnswerAsync(TcpClient client, SslStream stream, int kind, byte[] body)
    {
        switch (kind >> 4)
        {
            case 1:
                await WelcomeAsync(client, stream, body);
                break;
            case 8:
                await stream.WriteAsync(new byte[] { 0x90, 3, body[0], body[1], ReadText(body, 2) == Topic ? (byte)1 : (byte)0x80 }, stopping.Token);
                if (DropAfterSubscribing)
                {
                    throw new EndOfStreamException();
                }

                await StartAsync(client, stream);
                break;
            case 4:
                Acknowledged++;
                break;
            case 12:
                await stream.WriteAsync(new byte[] { 0xD0, 0 }, stopping.Token);
                break;
            case 14:
                throw new EndOfStreamException();
            default:
                break;
        }

        Changed?.Invoke();
    }

    private async Task WelcomeAsync(TcpClient client, SslStream stream, byte[] body)
    {
        var clean = (body[7] & 2) != 0;
        var clientId = ReadText(body, 10);
        bool resumed;
        lock (gate)
        {
            resumed = !clean && !sessions.Add(clientId);
            connection = client;
            ConnectedClient = clientId;
            Connections++;
        }

        await stream.WriteAsync(new byte[] { 0x20, 2, resumed ? (byte)1 : (byte)0, RefuseConnections ? (byte)5 : (byte)0 }, stopping.Token);
    }

    private async Task StartAsync(TcpClient client, SslStream stream)
    {
        List<string> waiting;
        lock (gate)
        {
            if (!ReferenceEquals(connection, client))
            {
                return;
            }

            waiting = [.. backlog];
            backlog.Clear();
            subscriber = stream;
        }

        foreach (var payload in waiting)
        {
            await DeliverAsync(stream, payload);
        }
    }

    private async Task DeliverAsync(SslStream stream, string payload)
    {
        var topic = Encoding.UTF8.GetBytes(Topic);
        var number = ++nextPacket;
        byte[] packet =
        [
            (byte)(topic.Length >> 8), (byte)topic.Length, .. topic,
            (byte)(number >> 8), (byte)number, .. Encoding.UTF8.GetBytes(payload),
        ];

        var frame = new List<byte> { 0x32 };
        var length = packet.Length;
        do
        {
            var digit = length % 128;
            length /= 128;
            frame.Add((byte)(length > 0 ? digit | 0x80 : digit));
        }
        while (length > 0);
        frame.AddRange(packet);
        await stream.WriteAsync(frame.ToArray(), stopping.Token);
    }

    private async Task<(int Kind, byte[] Body)?> ReadPacketAsync(SslStream stream)
    {
        var single = new byte[1];
        await stream.ReadExactlyAsync(single, stopping.Token);
        var kind = single[0];
        var length = 0;
        var shift = 0;
        do
        {
            await stream.ReadExactlyAsync(single, stopping.Token);
            length |= (single[0] & 0x7F) << shift;
            shift += 7;
        }
        while ((single[0] & 0x80) != 0);

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, stopping.Token);
        return (kind, body);
    }

    private static string ReadText(byte[] body, int offset)
    {
        var length = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(offset));
        return Encoding.UTF8.GetString(body, offset + 2, length);
    }
}
