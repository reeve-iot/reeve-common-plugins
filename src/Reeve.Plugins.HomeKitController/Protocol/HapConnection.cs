using System.Net.Sockets;
using System.Threading.Channels;

namespace Reeve.Plugins.HomeKitController.Protocol;

internal sealed class HapConnection : IAsyncDisposable
{
    private readonly Stream stream;
    private readonly IDisposable? owner;
    private readonly string host;
    private readonly TimeSpan requestTimeout;
    private readonly SemaphoreSlim requestGate = new(1, 1);
    private readonly CancellationTokenSource closing = new();
    private readonly CancellationToken closed;
    private readonly Channel<HapMessage> events = Channel.CreateUnbounded<HapMessage>();
    private readonly List<byte> raw = [];
    private readonly List<byte> plain = [];
    private readonly byte[] readBuffer = new byte[8192];

    private HapSecureChannel? secure;
    private TaskCompletionSource<HapMessage>? pending;
    private Task? reader;
    private HapProtocolException? closeReason;
    private int disposed;

    public HapConnection(Stream stream, string host, TimeSpan requestTimeout, IDisposable? owner = null)
    {
        this.stream = stream;
        this.host = host;
        this.requestTimeout = requestTimeout;
        this.owner = owner;
        closed = closing.Token;
    }

    public static async Task<HapConnection> OpenAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectTimeout.CancelAfter(timeout);
            try
            {
                await client.ConnectAsync(host, port, connectTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"The accessory at {host}:{port} did not accept a connection within {timeout.TotalSeconds:0} s.");
            }

            return new HapConnection(client.GetStream(), host, timeout, client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public ChannelReader<HapMessage> Events => events.Reader;

    public async Task<HapMessage> ExchangePlainAsync(byte[] request, CancellationToken cancellationToken)
    {
        if (secure is not null)
        {
            throw new InvalidOperationException("The connection is already encrypted.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closed);
        timeout.CancelAfter(requestTimeout);
        try
        {
            await stream.WriteAsync(request, timeout.Token).ConfigureAwait(false);
            while (true)
            {
                if (HapHttp.TryParse(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(plain), out var message, out var consumed))
                {
                    plain.RemoveRange(0, consumed);
                    return message!;
                }

                var read = await stream.ReadAsync(readBuffer, timeout.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new HapProtocolException("The accessory closed the connection during pairing.");
                }

                plain.AddRange(readBuffer.AsSpan(0, read));
                RefuseOversizedMessage();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The accessory did not answer within {requestTimeout.TotalSeconds:0} s.");
        }
    }

    public void StartSecure(byte[] writeKey, byte[] readKey)
    {
        if (plain.Count > 0)
        {
            throw new HapProtocolException("The accessory sent data before the session was encrypted.");
        }

        secure = new HapSecureChannel(writeKey, readKey);
        reader = Task.Run(ReadLoopAsync, CancellationToken.None);
    }

    public async Task<HapMessage> SendAsync(string method, string target, string? contentType, byte[] body, CancellationToken cancellationToken)
    {
        var channel = secure ?? throw new InvalidOperationException("The connection is not encrypted yet.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closed);
        timeout.CancelAfter(requestTimeout);
        try
        {
            await requestGate.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HapProtocolException("The connection to the accessory is closed or busy.");
        }

        var sending = false;
        var completion = new TaskCompletionSource<HapMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            pending = completion;
            timeout.Token.ThrowIfCancellationRequested();
            sending = true;
            var frame = channel.Encrypt(HapHttp.BuildRequest(method, target, host, contentType, body));
            await stream.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
            return await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (
            completion.Task.IsCompletedSuccessfully && ex is (OperationCanceledException or IOException or ObjectDisposedException))
        {
            return await completion.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var problem = $"The accessory did not answer {method} {PathOf(target)} within {requestTimeout.TotalSeconds:0} s.";
            throw await InterruptAsync(problem, sending, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new HapConnectionLostException("The connection to the accessory broke while sending a request.", ex);
        }
        catch (HapProtocolException ex)
        {
            throw new HapConnectionLostException(ex.Message, ex);
        }
        finally
        {
            pending = null;
            requestGate.Release();
        }
    }

    private async Task<Exception> InterruptAsync(string problem, bool sending, CancellationToken cancellationToken)
    {
        if (closed.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ended = new HapProtocolException("The connection to the accessory is closed.");
            return sending ? new HapConnectionLostException(ended.Message, ended) : ended;
        }

        closeReason = new HapProtocolException(
            cancellationToken.IsCancellationRequested ? "A request to the accessory was cancelled." : problem);
        await CloseAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new TimeoutException(problem);
    }

    private static string PathOf(string target)
    {
        var query = target.IndexOf('?', StringComparison.Ordinal);
        return query < 0 ? target : target[..query];
    }

    private async Task ReadLoopAsync()
    {
        Exception? failure = null;
        try
        {
            while (!closed.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(readBuffer, closed).ConfigureAwait(false);
                if (read == 0)
                {
                    failure = new HapProtocolException("The accessory closed the connection.");
                    break;
                }

                raw.AddRange(readBuffer.AsSpan(0, read));
                Drain();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            failure = closeReason;
        }
        catch (Exception ex) when (ex is IOException or SocketException or HapProtocolException)
        {
            failure = ex as HapProtocolException ?? new HapProtocolException("The connection to the accessory broke.", ex);
        }

        failure ??= new HapProtocolException("The connection to the accessory was closed.");
        events.Writer.TryComplete(failure);
        pending?.TrySetException(failure);
        await CloseAsync().ConfigureAwait(false);
    }

    private Task CloseAsync() => Volatile.Read(ref disposed) == 0 ? closing.CancelAsync() : Task.CompletedTask;

    private void RefuseOversizedMessage()
    {
        if (plain.Count > HapHttp.MaxMessageBytes)
        {
            throw new HapProtocolException("The accessory sent a message larger than the plugin accepts.");
        }
    }

    private void Drain()
    {
        while (secure!.TryDecrypt(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(raw), out var decrypted, out var consumed))
        {
            raw.RemoveRange(0, consumed);
            plain.AddRange(decrypted);
        }

        while (HapHttp.TryParse(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(plain), out var message, out var consumed))
        {
            plain.RemoveRange(0, consumed);
            if (message!.IsEvent)
            {
                events.Writer.TryWrite(message);
            }
            else
            {
                pending?.TrySetResult(message);
            }
        }

        RefuseOversizedMessage();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        await closing.CancelAsync().ConfigureAwait(false);
        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }

        owner?.Dispose();
        if (reader is not null)
        {
            await reader.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        events.Writer.TryComplete();
        await requestGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        closing.Dispose();
    }
}
