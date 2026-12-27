using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Plugins.Broadlink.Simulator;

public sealed class SimulatedDevice : IAsyncDisposable
{
    private static readonly byte[] FactoryKey =
        [0x09, 0x76, 0x28, 0x34, 0x3f, 0xe9, 0x9e, 0x23, 0x76, 0x5c, 0x15, 0x13, 0xac, 0xcf, 0x8b, 0x02];

    private static readonly byte[] Vector =
        [0x56, 0x2e, 0x17, 0x99, 0x6d, 0x09, 0x3d, 0x28, 0xdd, 0xb3, 0xba, 0x69, 0x5a, 0x2e, 0x6f, 0x58];

    private readonly UdpClient udp;
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;
    private readonly object gate = new();
    private byte[] sessionKey = FactoryKey;
    private uint sessionId;

    public SimulatedDevice(IPAddress address, int port, ushort productId, byte[] mac, string name, DeviceBehaviour behaviour,
        SimulatedDevice? sessionFrom = null)
    {
        ProductId = productId;
        Mac = mac;
        Name = name;
        Behaviour = behaviour;
        if (sessionFrom is not null)
        {
            sessionId = sessionFrom.sessionId;
            sessionKey = sessionFrom.sessionKey;
        }

        udp = new UdpClient(new IPEndPoint(address, port));
        EndPoint = (IPEndPoint)udp.Client.LocalEndPoint!;
        loop = Task.Run(ServeAsync, stop.Token);
    }

    public IPEndPoint EndPoint { get; }

    public ushort ProductId { get; }

    public byte[] Mac { get; }

    public string Name { get; }

    public DeviceBehaviour Behaviour { get; }

    public bool Locked { get; set; }

    public bool Silent { get; set; }

    public bool AnswersWatchdog { get; set; }

    public int AuthenticationCount { get; private set; }

    public int WatchdogFeeds { get; private set; }

    public void ExpireSession()
    {
        lock (gate)
        {
            sessionId = 0;
            sessionKey = RandomNumberGenerator.GetBytes(16);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        udp.Dispose();
        try
        {
            await loop;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        stop.Dispose();
    }

    private async Task ServeAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            var received = await udp.ReceiveAsync(stop.Token);
            byte[]? answer;
            lock (gate)
            {
                answer = Silent ? null : Answer(received.Buffer);
            }

            if (answer is not null)
            {
                await udp.SendAsync(answer, received.RemoteEndPoint, stop.Token);
            }
        }
    }

    private byte[]? Answer(byte[] datagram)
    {
        if (datagram.Length == 0x30 && datagram[0] == 0)
        {
            return AnswerPlain(datagram[0x26]);
        }

        if (datagram.Length < 0x38 || datagram[0] != 0x5a || datagram[1] != 0xa5 || !ChecksumHolds(datagram, 0x20))
        {
            return null;
        }

        var command = datagram[0x26] | datagram[0x27] << 8;
        var counter = new[] { datagram[0x28], datagram[0x29] };
        var claimedSession = BitConverter.ToUInt32(datagram, 0x30);
        var body = datagram[0x38..];

        if (command == 0x65)
        {
            return Authenticate(counter);
        }

        if (command != 0x6a)
        {
            return null;
        }

        if (sessionId == 0 || claimedSession != sessionId)
        {
            return Envelope(0x3ee, counter, -7, [], sessionKey);
        }

        var request = Crypt(body, sessionKey, encrypt: false);
        if (((0xbeaf + request.Sum(b => b)) & 0xffff) != (datagram[0x34] | datagram[0x35] << 8))
        {
            return null;
        }

        var result = IsFirmwareQuestion(request)
            ? new Outcome(0, [0, 0, 0, 0, 57, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0])
            : Behaviour.Handle(request);
        return Envelope(0x3ee, counter, result.Error, result.Payload, sessionKey);
    }

    private byte[]? AnswerPlain(byte kind)
    {
        switch (kind)
        {
            case 1:
                WatchdogFeeds++;
                return AnswersWatchdog ? WatchdogAnswer() : null;
            case 6:
                return Announce();
            default:
                return null;
        }
    }

    private byte[] Authenticate(byte[] counter)
    {
        if (Locked)
        {
            return Envelope(0x3e9, counter, -1, [], FactoryKey);
        }

        AuthenticationCount++;
        sessionId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        sessionKey = RandomNumberGenerator.GetBytes(16);
        var grant = new byte[0x20];
        BitConverter.GetBytes(sessionId).CopyTo(grant, 0);
        sessionKey.CopyTo(grant, 4);
        return Envelope(0x3e9, counter, 0, grant, FactoryKey);
    }

    private static bool IsFirmwareQuestion(byte[] request) =>
        request.Length == 16 && request[0] == 0x68 && request.Skip(1).All(b => b == 0);

    private static byte[] WatchdogAnswer()
    {
        var packet = new byte[0x30];
        packet[0x26] = 2;
        WriteChecksum(packet, 0x20);
        return packet;
    }

    private byte[] Announce()
    {
        var packet = new byte[0x80];
        packet[0x34] = (byte)(ProductId & 0xff);
        packet[0x35] = (byte)(ProductId >> 8);
        for (var i = 0; i < 6; i++)
        {
            packet[0x3a + i] = Mac[5 - i];
        }

        Encoding.UTF8.GetBytes(Name).CopyTo(packet, 0x40);
        packet[0x7f] = Locked ? (byte)1 : (byte)0;
        WriteChecksum(packet, 0x20);
        return packet;
    }

    private byte[] Envelope(int command, byte[] counter, short error, byte[] payload, byte[] key)
    {
        var padded = new byte[(payload.Length + 15) / 16 * 16];
        payload.CopyTo(padded, 0);
        var sealedBody = Crypt(padded, key, encrypt: true);
        var packet = new byte[0x38 + sealedBody.Length];
        new byte[] { 0x5a, 0xa5, 0xaa, 0x55, 0x5a, 0xa5, 0xaa, 0x55 }.CopyTo(packet, 0);
        BitConverter.GetBytes(error).CopyTo(packet, 0x22);
        packet[0x24] = (byte)(ProductId & 0xff);
        packet[0x25] = (byte)(ProductId >> 8);
        packet[0x26] = (byte)(command & 0xff);
        packet[0x27] = (byte)(command >> 8);
        counter.CopyTo(packet, 0x28);
        for (var i = 0; i < 6; i++)
        {
            packet[0x2a + i] = Mac[5 - i];
        }

        BitConverter.GetBytes(sessionId).CopyTo(packet, 0x30);
        var bodySum = 0xbeaf + payload.Sum(b => b);
        packet[0x34] = (byte)(bodySum & 0xff);
        packet[0x35] = (byte)(bodySum >> 8 & 0xff);
        sealedBody.CopyTo(packet, 0x38);
        WriteChecksum(packet, 0x20);
        return packet;
    }

    private static byte[] Crypt(byte[] data, byte[] key, bool encrypt)
    {
        if (data.Length == 0)
        {
            return [];
        }

        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = key;
        aes.IV = Vector;
        using var transform = encrypt ? aes.CreateEncryptor() : aes.CreateDecryptor();
        return transform.TransformFinalBlock(data, 0, data.Length);
    }

    private static bool ChecksumHolds(byte[] packet, int at) =>
        ChecksumWithout(packet, at) == (packet[at] | packet[at + 1] << 8);

    private static void WriteChecksum(byte[] packet, int at)
    {
        var sum = ChecksumWithout(packet, at);
        packet[at] = (byte)(sum & 0xff);
        packet[at + 1] = (byte)(sum >> 8);
    }

    private static int ChecksumWithout(byte[] packet, int at)
    {
        var sum = 0xbeaf;
        for (var i = 0; i < packet.Length; i++)
        {
            if (i != at && i != at + 1)
            {
                sum += packet[i];
            }
        }

        return sum & 0xffff;
    }
}

public readonly record struct Outcome(short Error, byte[] Payload)
{
    public static Outcome Ok(byte[] payload) => new(0, payload);

    public static Outcome Refused(short error) => new(error, []);
}

public abstract class DeviceBehaviour
{
    public abstract Outcome Handle(byte[] request);
}
