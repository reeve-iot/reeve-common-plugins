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

    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(20);

    public static async Task RunAsync(
        string stream,
        ProtectConfiguration configuration,
        RemoteCertificateValidationCallback? hostTrust,
        Action opened,
        Func<JsonObject, ValueTask> received,
        CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader(ProtectApiClient.ApiKeyHeader, configuration.ApiKey);
        socket.Options.KeepAliveInterval = KeepAlive;
        socket.Options.KeepAliveTimeout = KeepAlive;
        socket.Options.RemoteCertificateValidationCallback = Validation(configuration.PinnedCertSha256, hostTrust);

        try
        {
            await socket.ConnectAsync(configuration.SocketUri(stream), cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            throw new ProtectApiException(
                $"The console at {configuration.BaseUri.Authority} did not open its {stream} stream: {ex.Message}", ex);
        }

        opened();
        try
        {
            await ReadAsync(socket, stream, configuration, received, cancellationToken).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            throw new ProtectApiException(
                $"The {stream} stream of the console at {configuration.BaseUri.Authority} broke: {ex.Message}", ex);
        }
    }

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

            message.Write(buffer, 0, frame.Count);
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
