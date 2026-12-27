using System.Net;
using System.Net.Sockets;

namespace Reeve.Plugins.Broadlink.Protocol;

internal sealed class BroadlinkUdpTransport : IBroadlinkTransport
{
    private const int MaxDatagramSize = 2048;

    private readonly Socket socket;
    private readonly IPEndPoint device;

    public BroadlinkUdpTransport(IPEndPoint device)
    {
        this.device = device;
        socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken) =>
        await socket.SendToAsync(datagram, SocketFlags.None, device, cancellationToken).ConfigureAwait(false);

    public async ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxDatagramSize];
        while (true)
        {
            var result = await socket
                .ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken)
                .ConfigureAwait(false);
            if (result.RemoteEndPoint is IPEndPoint from && from.Address.Equals(device.Address))
            {
                return buffer.AsSpan(0, result.ReceivedBytes).ToArray();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
