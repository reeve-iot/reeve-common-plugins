using System.Net.WebSockets;
using System.Text;

namespace Reeve.Plugins.SamsungTv;

internal enum ChannelOpenStatus { Connected, Unauthorized, TimedOut, Unreachable, CertificateChanged }

internal sealed record ChannelOpenResult(
    ChannelOpenStatus Status, SamsungTvChannel? Channel = null, string? Token = null, string? Reason = null, string? Certificate = null);

internal sealed record ChannelEndpoint(string Host, int Port, bool Tls, string? Certificate);

internal sealed class SamsungTvChannel : IAsyncDisposable
{
    private const int MaxMessageBytes = 1024 * 1024;

    private readonly ClientWebSocket socket;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly TaskCompletionSource appsArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task receiveLoop = Task.CompletedTask;
    private volatile IReadOnlyList<SamsungTvApp>? apps;
    private volatile string? lastError;
    private int disposed;

    private SamsungTvChannel(ClientWebSocket socket) => this.socket = socket;

    public bool IsAlive => disposed == 0 && socket.State is WebSocketState.Open;

    public IReadOnlyList<SamsungTvApp>? Apps => apps;

    public string? LastError => lastError;

    public bool AppsRequested { get; private set; }

    public static async Task<ChannelOpenResult> OpenAsync(
        ChannelEndpoint endpoint, string? token, TimeSpan connectTimeout, TimeSpan answerTimeout, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        string? presented = null;
        if (endpoint.Tls)
        {
            socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            {
                presented = certificate?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
                return presented is not null
                    && (endpoint.Certificate is null || string.Equals(presented, endpoint.Certificate, StringComparison.OrdinalIgnoreCase));
            };
        }

        var channel = new SamsungTvChannel(socket);
        var upgraded = false;
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connect.CancelAfter(connectTimeout);
                await socket.ConnectAsync(SamsungTvProtocol.ChannelUri(endpoint.Host, endpoint.Port, endpoint.Tls, token), connect.Token).ConfigureAwait(false);
            }
            upgraded = true;

            using var answer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            answer.CancelAfter(answerTimeout);
            while (true)
            {
                var text = await channel.ReceiveTextAsync(answer.Token).ConfigureAwait(false);
                if (text is null)
                    return await channel.FailAsync(ChannelOpenStatus.Unreachable, "the TV closed the connection").ConfigureAwait(false);
                var first = SamsungTvProtocol.ParseEvent(text);
                switch (first?.Kind)
                {
                    case SamsungTvEventKind.Connected:
                        channel.receiveLoop = Task.Run(channel.ReceiveLoopAsync, CancellationToken.None);
                        return new ChannelOpenResult(ChannelOpenStatus.Connected, channel, first.Token, Certificate: presented);
                    case SamsungTvEventKind.Unauthorized:
                        return await channel.FailAsync(ChannelOpenStatus.Unauthorized, "the TV refused the connection").ConfigureAwait(false);
                    case SamsungTvEventKind.TimedOut:
                        return await channel.FailAsync(ChannelOpenStatus.TimedOut, "nobody accepted on the TV").ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return await channel.FailAsync(
                upgraded ? ChannelOpenStatus.TimedOut : ChannelOpenStatus.Unreachable, "the TV did not answer in time").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            if (presented is not null && endpoint.Certificate is not null
                && !string.Equals(presented, endpoint.Certificate, StringComparison.OrdinalIgnoreCase))
                return await channel.FailAsync(ChannelOpenStatus.CertificateChanged, "the TV presents another certificate").ConfigureAwait(false);
            return await channel.FailAsync(ChannelOpenStatus.Unreachable, ex.Message).ConfigureAwait(false);
        }
        catch
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<ChannelOpenResult> FailAsync(ChannelOpenStatus status, string reason)
    {
        await DisposeAsync().ConfigureAwait(false);
        return new ChannelOpenResult(status, Reason: reason);
    }

    public async Task SendAsync(string json, CancellationToken ct)
    {
        await sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        finally
        {
            sendGate.Release();
        }
    }

    public async Task RequestAppsAsync(TimeSpan wait, TimeProvider clock, CancellationToken ct)
    {
        AppsRequested = true;
        await SendAsync(SamsungTvProtocol.InstalledApps(), ct).ConfigureAwait(false);
        try
        {
            await appsArrived.Task.WaitAsync(wait, clock, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (await ReceiveTextAsync(stop.Token).ConfigureAwait(false) is { } text)
            {
                var message = SamsungTvProtocol.ParseEvent(text);
                if (message?.Kind is SamsungTvEventKind.InstalledApps)
                {
                    apps = message.Apps;
                    appsArrived.TrySetResult();
                }
                else if (message?.Kind is SamsungTvEventKind.Error)
                {
                    lastError = message.Message;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
        {
        }
        socket.Abort();
    }

    private async Task<string?> ReceiveTextAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType is WebSocketMessageType.Close) return null;
            await message.WriteAsync(buffer.AsMemory(0, result.Count), ct).ConfigureAwait(false);
            if (message.Length > MaxMessageBytes) throw new WebSocketException("The TV sent a message that is too large.");
            if (!result.EndOfMessage) continue;
            if (result.MessageType is WebSocketMessageType.Text) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        socket.Abort();
        await receiveLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        socket.Dispose();
        stop.Dispose();
        sendGate.Dispose();
    }
}
