using System.Net.Sockets;
using AppleTvControlLibrary.Auth;
using AppleTvControlLibrary.Connection;
using AppleTvControlLibrary.Protocol;

namespace Reeve.Plugins.AppleTv.Links;

internal sealed class CompanionChannel : IAsyncDisposable
{
    private readonly TcpClient client;
    private readonly Task reading;
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CompanionChannel(TcpClient client)
    {
        this.client = client;
        Connection = new CompanionConnection();
        Protocol = new CompanionProtocol(Connection, new SrpAuthHandler())
        {
            AsyncSender = frame => client.GetStream().WriteAsync(frame).AsTask(),
        };
        reading = Task.Run(ReadAsync);
    }

    public CompanionConnection Connection { get; }

    public CompanionProtocol Protocol { get; }

    public Task Closed => closed.Task;

    public static async Task<CompanionChannel> OpenAsync(string host, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await client.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            client.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw new AppleTvUnreachableException($"The Apple TV at {host} does not answer on its Companion port {port}.", ex);
        }

        KeepAlive(client.Client);
        return new CompanionChannel(client);
    }

    private static void KeepAlive(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
    }

    private async Task ReadAsync()
    {
        Exception? failure = null;
        try
        {
            var buffer = new byte[4096];
            var stream = client.GetStream();
            while (!Connection.IsFaulted && await stream.ReadAsync(buffer).ConfigureAwait(false) is > 0 and var read)
                Connection.ReceiveData(buffer[..read]);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            failure = ex;
        }
        finally
        {
            client.Dispose();
            Connection.Fault(failure);
            closed.TrySetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Protocol.DisposeAsync().ConfigureAwait(false);
    }
}
