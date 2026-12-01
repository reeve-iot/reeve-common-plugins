using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Reeve.Plugins.MideaAc.Discovery;

namespace Reeve.Plugins.MideaAc.Tests.Discovery;

public class MideaUdpDatagramTransportTests
{
    [Fact]
    public async Task A_datagram_from_another_host_is_dropped_and_the_device_reply_is_returned()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var device = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        device.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var spoofer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        spoofer.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));

        await using var transport = new MideaUdpDatagramTransport(IPAddress.Loopback, ((IPEndPoint)device.LocalEndPoint!).Port);
        await transport.SendAsync(new byte[] { 0x01 }, timeout.Token);

        var probe = await device.ReceiveFromAsync(new byte[16], SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
        var transportEndPoint = probe.RemoteEndPoint;

        await spoofer.SendToAsync(new byte[] { 0xBA, 0xD0 }, SocketFlags.None, transportEndPoint, timeout.Token);
        await device.SendToAsync(new byte[] { 0x5A, 0x5A }, SocketFlags.None, transportEndPoint, timeout.Token);

        var reply = await transport.ReceiveAsync(timeout.Token);

        reply.Should().Equal(0x5A, 0x5A);
    }

    [Fact]
    public async Task Only_datagrams_from_another_host_leave_the_wait_to_the_caller_timeout()
    {
        using var device = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        device.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var spoofer = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        spoofer.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));

        await using var transport = new MideaUdpDatagramTransport(IPAddress.Loopback, ((IPEndPoint)device.LocalEndPoint!).Port);
        await transport.SendAsync(new byte[] { 0x01 }, CancellationToken.None);
        var probe = await device.ReceiveFromAsync(new byte[16], SocketFlags.None, new IPEndPoint(IPAddress.Any, 0));
        for (var i = 0; i < 8; i++)
            await spoofer.SendToAsync(new byte[] { 0xBA, 0xD0 }, SocketFlags.None, probe.RemoteEndPoint);

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var act = async () => await transport.ReceiveAsync(timeout.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
