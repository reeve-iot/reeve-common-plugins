using System.Buffers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace Reeve.Plugins.LgThinQ.Api;

internal sealed class ThinQPushCredentials : IDisposable
{
    private const int KeyBits = 2048;

    private ThinQPushCredentials(X509Certificate2 certificate, Uri server, string topic)
    {
        Certificate = certificate;
        Server = server;
        Topic = topic;
    }

    public X509Certificate2 Certificate { get; }

    public Uri Server { get; }

    public string Topic { get; }

    public static async Task<ThinQPushCredentials> RequestAsync(ThinQApi api, CancellationToken ct)
    {
        var server = await api.GetPushServerAsync(ct).ConfigureAwait(false);
        using var key = RSA.Create(KeyBits);
        var request = new CertificateRequest("CN=lg_thinq", key, HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1);
        var issued = await api.IssueCertificateAsync(Convert.ToBase64String(request.CreateSigningRequest()), ct).ConfigureAwait(false);
        using var certificate = X509Certificate2.CreateFromPem(issued.CertificatePem);
        return new ThinQPushCredentials(certificate.CopyWithPrivateKey(key), server, issued.Topic);
    }

    public void Dispose() => Certificate.Dispose();
}

internal sealed class ThinQPush : IAsyncDisposable
{
    private const int DefaultPort = 8883;

    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FarewellTimeout = TimeSpan.FromSeconds(2);

    private readonly IMqttClient client = new MqttClientFactory().CreateMqttClient();
    private int closing;

    private ThinQPush()
    {
    }

    public bool IsConnected => client.IsConnected;

    public bool ResumedSession { get; private set; }

    public static async Task<ThinQPush> ConnectAsync(
        ThinQPushCredentials credentials, string clientId, RemoteCertificateValidationCallback trust,
        Func<JsonObject, Task> onMessage, Action onClosed, TimeSpan timeout, CancellationToken ct)
    {
        var push = new ThinQPush();
        try
        {
            push.client.ApplicationMessageReceivedAsync += args =>
                Parse(args.ApplicationMessage.Payload) is { } message ? onMessage(message) : Task.CompletedTask;
            push.client.DisconnectedAsync += _ =>
            {
                if (Volatile.Read(ref push.closing) == 0)
                {
                    onClosed();
                }

                return Task.CompletedTask;
            };

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            await push.OpenAsync(Options(credentials, clientId, trust, timeout), credentials.Topic, limit.Token).ConfigureAwait(false);
            return push;
        }
        catch
        {
            await push.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closing, 1) != 0)
        {
            return;
        }

        try
        {
            if (client.IsConnected)
            {
                using var limit = new CancellationTokenSource(FarewellTimeout);
                await client.DisconnectAsync(new MqttClientDisconnectOptions(), limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is MqttCommunicationException or OperationCanceledException or IOException
                                       or SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }

        client.Dispose();
    }

    private static MqttClientOptions Options(
        ThinQPushCredentials credentials, string clientId, RemoteCertificateValidationCallback trust, TimeSpan timeout) =>
        new MqttClientOptionsBuilder()
            .WithClientId(clientId)
            .WithTcpServer(credentials.Server.Host, credentials.Server.Port > 0 ? credentials.Server.Port : DefaultPort)
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithCleanSession(false)
            .WithKeepAlivePeriod(KeepAlive)
            .WithTimeout(timeout)
            .WithTlsOptions(tls => tls
                .UseTls()
                .WithTargetHost(credentials.Server.Host)
                .WithSslProtocols(SslProtocols.Tls12 | SslProtocols.Tls13)
                .WithClientCertificates([credentials.Certificate])
                .WithCertificateValidationHandler(context =>
                    trust(context, context.Certificate, context.Chain, context.SslPolicyErrors)))
            .Build();

    private async Task OpenAsync(MqttClientOptions options, string topic, CancellationToken ct)
    {
        var connected = await client.ConnectAsync(options, ct).ConfigureAwait(false);
        if (connected.ResultCode != MqttClientConnectResultCode.Success)
        {
            throw new IOException($"LG's push server refused the connection ({connected.ResultCode}).");
        }

        ResumedSession = connected.IsSessionPresent;
        var subscribed = await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(topic, MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), ct).ConfigureAwait(false);
        if (subscribed.Items.Any(item => item.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2))
        {
            throw new IOException("LG's push server refused the subscription.");
        }
    }

    private static JsonObject? Parse(ReadOnlySequence<byte> payload)
    {
        try
        {
            return JsonNode.Parse(payload.ToArray()) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
