using System.Net;
using System.Net.Sockets;

namespace Reeve.Plugins.SamsungTv;

internal static class WakeOnLan
{
    public const int DefaultPort = 9;

    public static byte[] MagicPacket(byte[] mac)
    {
        var packet = new byte[6 + 16 * 6];
        packet.AsSpan(0, 6).Fill(0xFF);
        for (var i = 0; i < 16; i++) mac.CopyTo(packet, 6 + i * 6);
        return packet;
    }

    public static async Task SendAsync(byte[] mac, IPAddress address, int port, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        await socket.SendToAsync(MagicPacket(mac), SocketFlags.None, new IPEndPoint(address, port), ct).ConfigureAwait(false);
    }
}
