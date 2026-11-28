using System.Net;
using System.Net.Sockets;

namespace Reeve.Plugins.MideaAc.Discovery;

internal sealed class MideaUdpDatagramTransport : IMideaDatagramTransport
{
    private readonly IPEndPoint target;
    private readonly Socket socket;

    public MideaUdpDatagramTransport(IPAddress address, int port)
    {
        target = new IPEndPoint(address, port);
        socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken) =>
        new(socket.SendToAsync(datagram, SocketFlags.None, target, cancellationToken).AsTask());

    public async ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        var received = await socket
            .ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken)
            .ConfigureAwait(false);

        return buffer[..received.ReceivedBytes];
    }

    public ValueTask DisposeAsync()
    {
        socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
