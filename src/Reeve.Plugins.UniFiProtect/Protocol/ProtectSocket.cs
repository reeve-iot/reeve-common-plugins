using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.UniFiProtect.Protocol;

internal static class ProtectSocket
{
    internal const int MaxMessageBytes = 1024 * 1024;

    internal static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(20);

    public static async Task RunAsync(
        string stream,
        ProtectConfiguration configuration,
        RemoteCertificateValidationCallback? hostTrust,
        TimeProvider clock,
        TimeSpan keepAlive,
        Action opened,
        Func<JsonObject, ValueTask> received,
        CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader(ProtectApiClient.ApiKeyHeader, configuration.ApiKey);
        socket.Options.KeepAliveInterval = keepAlive;
        socket.Options.KeepAliveTimeout = keepAlive;
        using var http = new HttpMessageInvoker(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            SslOptions = { RemoteCertificateValidationCallback = Validation(configuration.PinnedCertSha256, hostTrust) },
        });

        await OpenAsync(socket, http, stream, configuration, clock, cancellationToken).ConfigureAwait(false);
        opened();
        try
        {
            await ReadAsync(socket, stream, configuration, received, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException
            && !cancellationToken.IsCancellationRequested)
        {
            throw Lost(stream, configuration, ex);
        }
    }

    private static async Task OpenAsync(
        ClientWebSocket socket, HttpMessageInvoker http, string stream, ProtectConfiguration configuration,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(OpenTimeout, clock);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            await socket.ConnectAsync(configuration.SocketUri(stream), http, opening.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ProtectApiException(
                $"The console at {configuration.BaseUri.Authority} did not open its {stream} stream in time.", ex);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException
            && !cancellationToken.IsCancellationRequested)
        {
            var console = configuration.BaseUri.Authority;
            var status = (int)socket.HttpStatusCode;
            throw new ProtectApiException(
                ProtectTransport.CertificateRefusal(ex, console, configuration.PinnedCertSha256 is not null)
                ?? $"The console at {console} did not open its {stream} stream: "
                + (status == 0 ? "the connection failed." : $"it answered HTTP {status}."), ex);
        }
    }

    private static ProtectApiException Lost(string stream, ProtectConfiguration configuration, Exception cause)
        => new($"The connection to the console at {configuration.BaseUri.Authority} was lost ({stream} stream).", cause);

    private static async Task ReadAsync(
        ClientWebSocket socket, string stream, ProtectConfiguration configuration,
        Func<JsonObject, ValueTask> received, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close)
            {
                throw new ProtectApiException(
                    $"The console at {configuration.BaseUri.Authority} closed its {stream} stream.");
            }

            if (message.Length + frame.Count > MaxMessageBytes)
            {
                throw new ProtectApiException(
                    $"The console at {configuration.BaseUri.Authority} sent a message of more than "
                  + $"{MaxMessageBytes} bytes on its {stream} stream.");
            }

            await message.WriteAsync(buffer.AsMemory(0, frame.Count), cancellationToken).ConfigureAwait(false);
            if (!frame.EndOfMessage)
            {
                continue;
            }

            if (frame.MessageType == WebSocketMessageType.Text && Parse(message) is { } parsed)
            {
                await received(parsed).ConfigureAwait(false);
            }

            message.SetLength(0);
        }
    }

    private static JsonObject? Parse(MemoryStream message)
    {
        try
        {
            return JsonNode.Parse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static RemoteCertificateValidationCallback Validation(
        string? pinnedSha256, RemoteCertificateValidationCallback? hostTrust)
    {
        if (pinnedSha256 is not null)
        {
            return (_, certificate, _, _) => certificate is not null
                && string.Equals(Thumbprint(certificate), pinnedSha256, StringComparison.OrdinalIgnoreCase);
        }

        return hostTrust ?? ((_, _, _, errors) => errors == SslPolicyErrors.None);
    }

    private static string Thumbprint(X509Certificate certificate)
        => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
}
