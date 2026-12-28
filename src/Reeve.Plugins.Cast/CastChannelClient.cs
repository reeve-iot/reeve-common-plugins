using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Reeve.Plugins.Cast.Protocol;

namespace Reeve.Plugins.Cast;

internal sealed partial class CastChannelClient : IAsyncDisposable
{
    private const int MaxFrameBytes = 1 << 20;

    private readonly string host;
    private readonly int port;
    private readonly int heartbeatSeconds;
    private readonly ILogger logger;

    private TcpClient? tcp;
    private SslStream? ssl;
    private CancellationTokenSource? cts;
    private Task? loop;
    private volatile bool connected;

    private long lastReceivedTicks;

    private byte[]? pendingAuthNonce;

    private readonly SemaphoreSlim writeLock = new(1, 1);

    private int requestIdSeq = 1;

    public int NextRequestId() => Interlocked.Increment(ref requestIdSeq);

    public event Func<string, CancellationToken, Task>? OnReceiverStatus;

    public event Func<string, CancellationToken, Task>? OnMediaStatus;

    public event Func<CancellationToken, Task>? OnConnected;

    public event Func<Task>? OnDisconnected;

    public bool IsConnected => connected;

    internal TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal CastDeviceAuthenticator Authenticator { get; init; } = CastDeviceAuthenticator.Google;

    internal bool AllowUnverifiedDevices { get; init; }

    internal CastDeviceIdentity? Identity { get; init; }

    public string? MediaTransportId { get; private set; }

    public CastChannelClient(string host, int port, int heartbeatSeconds, ILogger logger)
        => (this.host, this.port, this.heartbeatSeconds, this.logger) = (host, port, heartbeatSeconds, logger);

    public Task StartAsync(CancellationToken ct)
    {
        cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        loop = Task.Run(() => RunAsync(cts.Token), cts.Token);
        return Task.CompletedTask;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = 1000;
        const int maxBackoff = 30000;

        while (!ct.IsCancellationRequested)
        {
            var wasConnected = false;
            try
            {
                LogConnecting(logger, host, port);
                using (var connectDeadline = new CancellationTokenSource(ConnectTimeout, Clock))
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct, connectDeadline.Token))
                {
                    tcp = new TcpClient();
                    await tcp.ConnectAsync(host, port, connectCts.Token);

                    var stream = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
                        userCertificateValidationCallback: (_, certificate, _, _) => certificate is not null);
                    try
                    {
                        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host },
                            connectCts.Token);
                        await AuthenticateDeviceAsync(stream, connectCts.Token, ct);
                    }
                    catch
                    {
                        await stream.DisposeAsync();
                        throw;
                    }

                    ssl = stream;
                }

                connected = true;
                wasConnected = true;
                backoff = 1000;

                Interlocked.Exchange(ref lastReceivedTicks, Clock.GetUtcNow().Ticks);

                await SendAsync(CastNamespaces.Connection, CastNamespaces.PlatformReceiverId,
                    """{"type":"CONNECT"}""", ct);
                await SendAsync(CastNamespaces.Receiver, CastNamespaces.PlatformReceiverId,
                    """{"type":"GET_STATUS","requestId":1}""", ct);

                if (OnConnected is { } onConnected) await onConnected(ct);

                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var heartbeatTask = HeartbeatLoopAsync(heartbeatCts.Token);

                await ReceiveLoopAsync(ct);

                await heartbeatCts.CancelAsync();
                try { await heartbeatTask; } catch (OperationCanceledException) { }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (CastOtherDeviceException)
            {
                logger.LogWarning(
                    "[Cast:{Host}] Another Cast device answers at this address than before; nothing is sent to it. Trying again in {Backoff} ms.",
                    host, Jitter(backoff).TotalMilliseconds);
            }
            catch (CastDeviceRejectedException ex)
            {
                logger.LogWarning(
                    "[Cast:{Host}] Rejected: the device failed Cast device authentication: {Reason}. Retrying in {Backoff} ms; set AllowUnverifiedDevices to accept devices that cannot prove they are certified Cast hardware.",
                    host, ex.Message, Jitter(backoff).TotalMilliseconds);
            }
            catch (Exception ex)
            {
                logger.LogWarning("[Cast:{Host}] Connection lost: {Message}. Reconnecting in {Backoff} ms.",
                    host, ex.Message, Jitter(backoff).TotalMilliseconds);
            }
            finally
            {
                Cleanup();
                if (wasConnected) await TellDisconnectedAsync();
            }

            try { await Task.Delay(Jitter(backoff), Clock, ct); }
            catch (OperationCanceledException) { break; }

            backoff = Math.Min(backoff * 2, maxBackoff);
        }
    }

    private async Task AuthenticateDeviceAsync(SslStream stream, CancellationToken connectToken, CancellationToken ct)
    {
        var nonce = CastDeviceAuthenticator.NewNonce();
        await WriteAsync(stream, new CastMessage
        {
            ProtocolVersion = CastMessage.Types.ProtocolVersion.Castv210,
            SourceId = CastNamespaces.PlatformSenderId,
            DestinationId = CastNamespaces.PlatformReceiverId,
            Namespace = CastNamespaces.DeviceAuth,
            PayloadType = CastMessage.Types.PayloadType.Binary,
            PayloadBinary = CastDeviceAuthenticator.Challenge(nonce).ToByteString(),
        }, connectToken);

        if (AllowUnverifiedDevices && Identity is not { Known: true })
        {
            pendingAuthNonce = nonce;
            _ = WarnIfUnansweredAsync(nonce, ct);
            return;
        }

        CastDeviceAuthResult result;
        try
        {
            result = await ReadDeviceAuthReplyAsync(stream, connectToken) is { } reply
                ? Verify(reply, nonce, stream)
                : new CastDeviceAuthResult.Rejected("the connection closed before the device answered the challenge");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result = new CastDeviceAuthResult.Rejected("the device did not answer the challenge in time");
        }

        if (result is not CastDeviceAuthResult.Verified verified)
        {
            var reason = ((CastDeviceAuthResult.Rejected)result).Reason;
            if (!AllowUnverifiedDevices) throw new CastDeviceRejectedException(reason);
            LogAcceptedUnverified(reason);
            return;
        }

        if (Identity?.Accept(verified.DeviceKey) is false) throw new CastOtherDeviceException();
        LogVerified(verified);
    }

    private CastDeviceAuthResult Verify(DeviceAuthMessage reply, byte[] nonce, SslStream stream) =>
        stream.RemoteCertificate is X509Certificate2 presented
            ? Authenticator.Verify(reply, nonce, presented)
            : new CastDeviceAuthResult.Rejected("the device presented no TLS certificate");

    private void LogVerified(CastDeviceAuthResult.Verified verified) =>
        LogAuthenticated(logger, host, verified.DeviceSubject);

    private void CompleteUnverifiedAuthentication(CastMessage msg)
    {
        if (Interlocked.Exchange(ref pendingAuthNonce, null) is not { } nonce || ssl is not { } stream) return;

        CastDeviceAuthResult result;
        try
        {
            result = Verify(DeviceAuthMessage.Parser.ParseFrom(msg.PayloadBinary), nonce, stream);
        }
        catch (InvalidProtocolBufferException ex)
        {
            result = new CastDeviceAuthResult.Rejected($"its challenge answer cannot be read: {ex.Message}");
        }

        if (result is CastDeviceAuthResult.Verified verified)
        {
            Identity?.Accept(verified.DeviceKey);
            LogVerified(verified);
            return;
        }

        LogAcceptedUnverified(((CastDeviceAuthResult.Rejected)result).Reason);
    }

    private async Task WarnIfUnansweredAsync(byte[] nonce, CancellationToken ct)
    {
        try { await Task.Delay(ConnectTimeout, Clock, ct); }
        catch (OperationCanceledException) { return; }

        if (Interlocked.CompareExchange(ref pendingAuthNonce, null, nonce) == nonce)
            LogAcceptedUnverified("the device did not answer the challenge in time");
    }

    private void LogAcceptedUnverified(string reason) =>
        logger.LogWarning(
            "[Cast:{Host}] Accepted unverified because AllowUnverifiedDevices is on: the device failed Cast device authentication: {Reason}.",
            host, reason);

    private async Task<DeviceAuthMessage?> ReadDeviceAuthReplyAsync(SslStream stream, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        while (true)
        {
            if (!await ReadExactAsync(lenBuf, ct, stream)) return null;

            var len = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
            if (len > MaxFrameBytes) return null;

            var msgBuf = new byte[len];
            if (!await ReadExactAsync(msgBuf, ct, stream)) return null;

            try
            {
                var msg = CastMessage.Parser.ParseFrom(msgBuf);
                if (msg.Namespace == CastNamespaces.DeviceAuth)
                    return DeviceAuthMessage.Parser.ParseFrom(msg.PayloadBinary);
            }
            catch (InvalidProtocolBufferException ex)
            {
                throw new CastDeviceRejectedException($"its challenge answer cannot be read: {ex.Message}");
            }
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(heartbeatSeconds), Clock, ct);

                var lastTicks = Interlocked.Read(ref lastReceivedTicks);
                var lastReceived = new DateTimeOffset(lastTicks, TimeSpan.Zero);
                if (Clock.GetUtcNow() - lastReceived > TimeSpan.FromSeconds(heartbeatSeconds * 3))
                {
                    logger.LogWarning("[Cast:{Host}] No message for {Timeout}s — dead socket; dropping.",
                        host, heartbeatSeconds * 3);
                    Cleanup();
                    return;
                }

                await SendAsync(CastNamespaces.Heartbeat, CastNamespaces.PlatformReceiverId,
                    """{"type":"PING"}""", ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            Cleanup();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var lenBuf = new byte[4];
        while (!ct.IsCancellationRequested)
        {
            if (!await ReadExactAsync(lenBuf, ct)) break;

            var len = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);

            if (len > MaxFrameBytes)
            {
                logger.LogWarning("[Cast:{Host}] Oversized frame ({Bytes} bytes > {Max}); dropping socket.",
                    host, len, MaxFrameBytes);
                break;
            }

            var msgBuf = new byte[len];
            if (!await ReadExactAsync(msgBuf, ct)) break;

            Interlocked.Exchange(ref lastReceivedTicks, Clock.GetUtcNow().Ticks);

            CastMessage msg;
            try { msg = CastMessage.Parser.ParseFrom(msgBuf); }
            catch (Exception ex)
            {
                logger.LogWarning("[Cast:{Host}] Failed to parse CastMessage ({Bytes} bytes): {Error}",
                    host, len, ex.Message);
                continue;
            }

            await DispatchAsync(msg, ct);
        }
    }

    private async Task DispatchAsync(CastMessage msg, CancellationToken ct)
    {
        switch (msg.Namespace)
        {
            case CastNamespaces.Heartbeat:
                return;

            case CastNamespaces.DeviceAuth:
                CompleteUnverifiedAuthentication(msg);
                return;

            case CastNamespaces.Receiver:
                await HandleReceiverMessageAsync(msg, ct);
                return;

            case CastNamespaces.Media:
                await HandleMediaMessageAsync(msg, ct);
                return;

            default:
                LogIgnoredNamespace(logger, host, msg.Namespace);
                return;
        }
    }

    private async Task HandleReceiverMessageAsync(CastMessage msg, CancellationToken ct)
    {
        if (TypeOf(msg.PayloadUtf8) != "RECEIVER_STATUS")
            return;

        await ConnectToRunningAppAsync(msg.PayloadUtf8, ct);

        if (OnReceiverStatus is null)
            return;

        try { await OnReceiverStatus(msg.PayloadUtf8, ct); }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Cast:{Host}] OnReceiverStatus handler threw", host);
        }
    }

    private async Task HandleMediaMessageAsync(CastMessage msg, CancellationToken ct)
    {
        if (TypeOf(msg.PayloadUtf8) != "MEDIA_STATUS" || OnMediaStatus is null)
            return;

        try { await OnMediaStatus(msg.PayloadUtf8, ct); }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Cast:{Host}] OnMediaStatus handler threw", host);
        }
    }

    private async Task ConnectToRunningAppAsync(string receiverJson, CancellationToken ct)
    {
        var tid = ExtractTransportId(receiverJson);

        if (tid is null)
        {
            MediaTransportId = null;
            return;
        }

        if (tid == MediaTransportId) return;

        MediaTransportId = tid;
        LogRunningAppChanged(logger, host, tid);

        await SendAsync(CastNamespaces.Connection, tid, """{"type":"CONNECT"}""", ct);
        await SendAsync(CastNamespaces.Media, tid, """{"type":"GET_STATUS","requestId":1}""", ct);
    }

    public Task SendAsync(string ns, string destinationId, string json, CancellationToken ct) =>
        WriteAsync(ssl, new CastMessage
        {
            ProtocolVersion = CastMessage.Types.ProtocolVersion.Castv210,
            SourceId = CastNamespaces.PlatformSenderId,
            DestinationId = destinationId,
            Namespace = ns,
            PayloadType = CastMessage.Types.PayloadType.String,
            PayloadUtf8 = json,
        }, ct);

    private async Task WriteAsync(SslStream? target, CastMessage msg, CancellationToken ct)
    {
        var body = msg.ToByteArray();
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);

        var stream = target ?? throw new InvalidOperationException("Not connected to Cast device.");

        await writeLock.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(frame, ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public Task SendReceiverAsync(string json, CancellationToken ct)
        => SendAsync(CastNamespaces.Receiver, CastNamespaces.PlatformReceiverId, json, ct);

    public Task SendMediaAsync(string json, CancellationToken ct)
        => MediaTransportId is { } tid
            ? SendAsync(CastNamespaces.Media, tid, json, ct)
            : throw new InvalidOperationException("No running app on this Cast device to receive a media command.");

    private async Task<bool> ReadExactAsync(byte[] buf, CancellationToken ct, SslStream? stream = null)
    {
        var read = 0;
        while (read < buf.Length)
        {
            int n;
            try { n = await (stream ?? ssl!).ReadAsync(buf.AsMemory(read), ct); }
            catch (OperationCanceledException) { throw; }
            catch { return false; }

            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private static string? TypeOf(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            return d.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? ExtractTransportId(string receiverJson)
    {
        try
        {
            using var d = JsonDocument.Parse(receiverJson);
            if (d.RootElement.TryGetProperty("status", out var s)
                && s.TryGetProperty("applications", out var apps)
                && apps.ValueKind == JsonValueKind.Array)
            {
                foreach (var app in apps.EnumerateArray())
                {
                    if (CastStateMapper.IsIdleScreen(app)) continue;
                    if (app.TryGetProperty("transportId", out var tid))
                        return tid.GetString();
                }
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static TimeSpan Jitter(int ms) => TimeSpan.FromMilliseconds(ms + (ms / 4));

    private async Task TellDisconnectedAsync()
    {
        try
        {
            if (OnDisconnected is { } onDisconnected) await onDisconnected();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Cast:{Host}] OnDisconnected handler threw", host);
        }
    }

    private void Cleanup()
    {
        connected = false;

        try { ssl?.Dispose(); }
        catch (Exception ex) { LogDisposeFailed(logger, host, ex); }
        try { tcp?.Dispose(); }
        catch (Exception ex) { LogDisposeFailed(logger, host, ex); }
        ssl = null;
        tcp = null;
        MediaTransportId = null;
        pendingAuthNonce = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (cts is not null) await cts.CancelAsync();
        if (loop is not null)
        {
            try { await loop; }
            catch (OperationCanceledException) when (cts?.IsCancellationRequested == true) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Cast:{Host}] Connection loop faulted during disposal", host);
            }
        }
        Cleanup();
        cts?.Dispose();
        writeLock.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Cast:{Host}] Disposing the connection failed.")]
    private static partial void LogDisposeFailed(ILogger logger, string host, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "[Cast:{Host}] Connecting on port {Port}...")]
    private static partial void LogConnecting(ILogger logger, string host, int port);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Cast:{Host}] Authenticated as certified Cast device {Subject}.")]
    private static partial void LogAuthenticated(ILogger logger, string host, string subject);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Cast:{Host}] Ignored message on namespace '{Ns}'")]
    private static partial void LogIgnoredNamespace(ILogger logger, string host, string ns);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[Cast:{Host}] Running app changed — connecting media namespace to {TransportId}")]
    private static partial void LogRunningAppChanged(ILogger logger, string host, string transportId);
}

internal sealed class CastDeviceRejectedException(string reason) : Exception(reason);

internal sealed class CastOtherDeviceException : Exception;
