using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.TpLink.Discovery;

internal sealed record ScanResult(IReadOnlyList<FoundAnswers> Found, bool IsComplete);

internal sealed partial class DeviceScanner(ILogger logger, Timings timings, TimeProvider clock, int maxReplies)
{
    private const int KasaPort = 9999;
    private static readonly int[] DiscoveryPorts = [20002, 20004];
    private const int Rounds = 3;
    private const int ReceiveBufferSize = 1024 * 1024;
    private const int MaxBroadcasts = 16;
    private const int RsaKeySize = 2048;

    private readonly string publicKeyPem = CreatePublicKey();

    public async Task<ScanResult> ScanAsync(IReadOnlyList<IPAddress> targets, CancellationToken cancellationToken)
    {
        var found = new ConcurrentDictionary<string, FoundAnswers>(StringComparer.Ordinal);
        var packet = new DiscoveryPacket(publicKeyPem);
        using var kasa = Open();
        using var tapo = Open();
        using var window = new CancellationTokenSource(timings.ScanRepeat * (Rounds - 1) + timings.ScanQuiet, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, window.Token);

        var proving = CollectAsync(tapo, packet.ReadReply, found, linked.Token);
        await Task.WhenAll(
            CollectAsync(kasa, DiscoveryPacket.ReadKasaReply, found, linked.Token),
            proving,
            SendAsync(kasa, tapo, packet.Probe, targets, linked.Token)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new ScanResult([.. found.Values], await proving.ConfigureAwait(false));
    }

    public static IReadOnlyList<IPAddress> LocalBroadcasts()
    {
        var broadcasts = new List<IPAddress> { IPAddress.Broadcast };
        try
        {
            broadcasts.AddRange(NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Where(unicast => unicast.Address.AddressFamily == AddressFamily.InterNetwork && unicast.PrefixLength is > 0 and < 31)
                .Select(unicast => DirectedBroadcast(unicast.Address, unicast.PrefixLength)));
        }
        catch (NetworkInformationException)
        {
        }

        return [.. broadcasts.Distinct().Take(MaxBroadcasts)];
    }

    internal static IPAddress DirectedBroadcast(IPAddress address, int prefixLength)
    {
        var bytes = address.GetAddressBytes();
        for (var bit = prefixLength; bit < bytes.Length * 8; bit++)
        {
            bytes[bit / 8] |= (byte)(0x80 >> (bit % 8));
        }

        return new IPAddress(bytes);
    }

    private static string CreatePublicKey()
    {
        using var rsa = RSA.Create(RsaKeySize);
        return rsa.ExportSubjectPublicKeyInfoPem() + "\n";
    }

    private static Socket Open()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true, ReceiveBufferSize = ReceiveBufferSize };
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        return socket;
    }

    private async Task SendAsync(Socket kasa, Socket tapo, byte[] probe, IReadOnlyList<IPAddress> targets, CancellationToken cancellationToken)
    {
        try
        {
            for (var round = 0; round < Rounds; round++)
            {
                foreach (var target in targets)
                {
                    await SendToAsync(kasa, DiscoveryPacket.KasaProbe, new IPEndPoint(target, KasaPort), cancellationToken).ConfigureAwait(false);
                    foreach (var port in DiscoveryPorts)
                    {
                        await SendToAsync(tapo, probe, new IPEndPoint(target, port), cancellationToken).ConfigureAwait(false);
                    }
                }

                await Task.Delay(timings.ScanRepeat, clock, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SendToAsync(Socket socket, byte[] probe, IPEndPoint target, CancellationToken cancellationToken)
    {
        try
        {
            await socket.SendToAsync(probe, SocketFlags.None, target, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            LogProbeNotSent(logger, target, ex.SocketErrorCode);
        }
    }

    private async Task<bool> CollectAsync(
        Socket socket, Func<byte[], IPEndPoint, FoundDevice?> read, ConcurrentDictionary<string, FoundAnswers> found, CancellationToken cancellationToken)
    {
        var buffer = new byte[ushort.MaxValue];
        for (var received = 0; received < maxReplies; received++)
        {
            try
            {
                var datagram = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken).ConfigureAwait(false);
                if (read(buffer[..datagram.ReceivedBytes], (IPEndPoint)datagram.RemoteEndPoint) is { } device)
                {
                    found.AddOrUpdate(device.Mac, FoundAnswers.Of(device), (_, known) => known.With(device));
                }
            }
            catch (OperationCanceledException)
            {
                return true;
            }
            catch (SocketException)
            {
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[tplink] a discovery probe to {Target} could not be sent: {Reason}")]
    private static partial void LogProbeNotSent(ILogger logger, IPEndPoint target, SocketError reason);
}
