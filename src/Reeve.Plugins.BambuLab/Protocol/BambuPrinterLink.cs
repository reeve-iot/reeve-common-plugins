using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace Reeve.Plugins.BambuLab.Protocol;

internal sealed class BambuCertificateMismatchException(string presentedFingerprint)
    : Exception("The printer presented a certificate other than the configured one.")
{
    public string PresentedFingerprint { get; } = presentedFingerprint;
}

internal sealed class BambuAccessDeniedException()
    : Exception("The printer refused the access code.");

internal sealed class BambuOtherPrinterException(string serial)
    : Exception($"The printer names itself {serial}.")
{
    public string Serial { get; } = serial;
}

internal sealed class BambuUnsupportedDeviceException(string model)
    : Exception($"The Bambu Lab {model} is not a 3D printer.")
{
    public string Model { get; } = model;
}

internal sealed class BambuPrinterLink : IAsyncDisposable
{
    private const string Username = "bblp";

    private readonly IMqttClient client;
    private readonly string requestTopic;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> unanswered = new(StringComparer.Ordinal);
    private int closing;

    private BambuPrinterLink(IMqttClient client, string requestTopic)
    {
        this.client = client;
        this.requestTopic = requestTopic;
    }

    public static async Task<BambuPrinterLink> ConnectAsync(
        BambuLabConfig config, Action<JsonObject> onReport, Action<string> onClosed, TimeSpan timeout, CancellationToken ct)
    {
        string? presented = null;
        var options = new MqttClientOptionsBuilder()
            .WithClientId($"reeve-{Guid.NewGuid():N}")
            .WithTcpServer(config.Host, config.Port)
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithCleanSession()
            .WithCredentials(Username, config.AccessCode)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTimeout(timeout)
            .WithTlsOptions(tls =>
            {
                tls.UseTls();
                tls.WithSslProtocols(SslProtocols.Tls12);
                tls.WithCertificateValidationHandler(context =>
                {
                    presented = context.Certificate.GetCertHashString(HashAlgorithmName.SHA256);
                    return string.Equals(presented, config.CertificateSha256, StringComparison.OrdinalIgnoreCase);
                });
            })
            .Build();

        var client = new MqttClientFactory().CreateMqttClient();
        var link = new BambuPrinterLink(client, $"device/{config.Serial}/request");
        try
        {
            client.ApplicationMessageReceivedAsync += args =>
            {
                if (Parse(args.ApplicationMessage.Payload) is { } report)
                {
                    link.TakeAnswer(report);
                    onReport(report);
                }

                return Task.CompletedTask;
            };
            client.DisconnectedAsync += args =>
            {
                link.AbandonAnswers();
                if (Volatile.Read(ref link.closing) == 0)
                {
                    onClosed(args.Exception?.GetBaseException().Message ?? args.ReasonString ?? args.Reason.ToString());
                }

                return Task.CompletedTask;
            };

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                await link.OpenAsync(options, $"device/{config.Serial}/report", config.Serial, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException($"The printer did not answer the connection within {timeout.TotalSeconds:0} s.", ex);
            }

            return link;
        }
        catch (Exception) when (presented is not null
                                && !string.Equals(presented, config.CertificateSha256, StringComparison.OrdinalIgnoreCase))
        {
            await link.DisposeAsync().ConfigureAwait(false);
            throw new BambuCertificateMismatchException(presented);
        }
        catch
        {
            await link.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task CommandAsync(IReadOnlyList<BambuRequest> commands, TimeSpan answerWait, CancellationToken ct)
    {
        if (!client.IsConnected)
        {
            throw new InvalidOperationException("The printer is not connected, so the command was not sent.");
        }

        var answers = commands
            .Select(command => (command.Command, Answer: unanswered.GetOrAdd(
                command.Sequence, _ => new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously)).Task))
            .ToList();
        try
        {
            foreach (var command in commands)
            {
                await SendAsync(command, ct).ConfigureAwait(false);
            }

            await Task.WhenAll(answers.Select(a => a.Answer)).WaitAsync(answerWait, ct).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!answers.Exists(a => a.Answer.IsFaulted))
        {
        }
        finally
        {
            foreach (var command in commands)
            {
                unanswered.TryRemove(command.Sequence, out _);
            }
        }

        foreach (var (name, answer) in answers.Where(a => a.Answer.IsCompletedSuccessfully))
        {
            if (answer.Result is { } refusal)
            {
                throw new InvalidOperationException(
                    $"The printer refused the '{name}' command: {refusal.TrimEnd('.')}."
                    + (commands.Count > 1 ? " Another part of the command may have been carried out." : string.Empty));
            }
        }
    }

    public async Task SendAsync(BambuRequest request, CancellationToken ct)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(requestTopic)
            .WithPayload(request.Payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
            .Build();
        var result = await client.PublishAsync(message, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            throw new IOException($"The printer did not take the message ({result.ReasonCode}).");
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
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await client.DisconnectAsync(new MqttClientDisconnectOptions(), limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is MqttCommunicationException or OperationCanceledException or IOException
                                       or SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }

        client.Dispose();
    }

    private void TakeAnswer(JsonObject report)
    {
        var body = report["print"] as JsonObject ?? report["system"] as JsonObject;
        if (body is not null
            && BambuJson.Text(body["result"]) is { } result
            && BambuJson.Text(body["sequence_id"]) is { } sequence
            && unanswered.TryGetValue(sequence, out var answer))
        {
            answer.TrySetResult(result.StartsWith("fail", StringComparison.OrdinalIgnoreCase)
                ? BambuJson.NonEmptyText(body["reason"]) ?? "no reason given"
                : null);
        }
    }

    private void AbandonAnswers()
    {
        foreach (var answer in unanswered.Values)
        {
            answer.TrySetException(new TimeoutException(
                "The connection to the printer closed before it answered the command. It may have been carried out."));
        }
    }

    private async Task OpenAsync(MqttClientOptions options, string reportTopic, string serial, CancellationToken ct)
    {
        var result = await client.ConnectAsync(options, ct).ConfigureAwait(false);
        if (result.ResultCode is MqttClientConnectResultCode.BadUserNameOrPassword or MqttClientConnectResultCode.NotAuthorized)
        {
            throw new BambuAccessDeniedException();
        }

        if (result.ResultCode != MqttClientConnectResultCode.Success)
        {
            throw new IOException($"The printer refused the MQTT connection ({result.ResultCode}).");
        }

        var subscribed = await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder().WithTopicFilter(filter => filter.WithTopic(reportTopic)).Build(), ct)
            .ConfigureAwait(false);
        if (subscribed.Items.Any(item => item.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2))
        {
            throw new IOException(
                $"The printer refused the subscription to the reports of serial number {serial}. Check the serial number.");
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

internal static class BambuCertificateProbe
{
    public static async Task<string> ReadFingerprintAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);

        string? fingerprint = null;
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
            await using var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    {
                        fingerprint = certificate?.GetCertHashString(HashAlgorithmName.SHA256);
                        return fingerprint is not null;
                    },
                },
                limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The printer at {host} did not answer the TLS handshake in time.");
        }

        return fingerprint ?? throw new IOException("The printer presented no TLS certificate.");
    }
}
