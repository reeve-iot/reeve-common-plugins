using System.Net;
using System.Net.Sockets;

namespace Reeve.Plugins.MideaAc.Protocol;

internal sealed class MideaTcpTransport : IMideaTransport
{
    private readonly IPEndPoint endPoint;
    private readonly TimeSpan connectTimeout;

    private Socket? socket;

    public MideaTcpTransport(IPAddress address, int port, TimeSpan connectTimeout)
    {
        this.endPoint = new IPEndPoint(address, port);
        this.connectTimeout = connectTimeout;
    }

    public async ValueTask ConnectAsync(CancellationToken cancellationToken)
    {
        if (socket is not null)
        {
            throw new InvalidOperationException("This transport has already been connected. Create a new one.");
        }

        var created = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(connectTimeout);

        try
        {
            await created.ConnectAsync(endPoint, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            created.Dispose();
            throw new MideaProtocolException($"Connecting to {endPoint} timed out after {connectTimeout.TotalSeconds:0.#} s.");
        }
        catch (SocketException ex)
        {
            created.Dispose();
            throw new MideaProtocolException($"Connecting to {endPoint} failed: {ex.SocketErrorCode}.", ex);
        }
        catch
        {
            created.Dispose();
            throw;
        }

        socket = created;
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        var active = socket ?? throw new InvalidOperationException("Transport is not connected.");

        while (!buffer.IsEmpty)
        {
            var sent = await active.SendAsync(buffer, SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (sent <= 0)
            {
                throw new MideaProtocolException("The socket accepted no bytes; the connection is gone.");
            }

            buffer = buffer[sent..];
        }
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var active = socket ?? throw new InvalidOperationException("Transport is not connected.");
        return active.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        var active = Interlocked.Exchange(ref socket, null);
        if (active is not null)
        {
            try
            {
                active.Shutdown(SocketShutdown.Both);
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }

            active.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
