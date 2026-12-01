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

    // Only the configured device may answer. Any other LAN host can send to the probe's ephemeral port, and a reply
    // taken from it would plant a wrong device id or use up the probe; such datagrams are dropped without counting
    // as a reply, and the caller's timeout still bounds the wait.
    public async ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        while (true)
        {
            var received = await socket
                .ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(AnyAddress, 0), cancellationToken)
                .ConfigureAwait(false);

            if (received.RemoteEndPoint is IPEndPoint sender && IsTarget(sender.Address))
                return buffer[..received.ReceivedBytes];
        }
    }

    private IPAddress AnyAddress =>
        target.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;

    private bool IsTarget(IPAddress sender)
    {
        var expected = target.Address.IsIPv4MappedToIPv6 ? target.Address.MapToIPv4() : target.Address;
        var actual = sender.IsIPv4MappedToIPv6 ? sender.MapToIPv4() : sender;
        return expected.Equals(actual);
    }

    public ValueTask DisposeAsync()
    {
        socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
