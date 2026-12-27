using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.TpLink.Simulator;

public enum Speech
{
    Kasa,
    KlapWithKasa,
    Klap,
    Passthrough,
}

public sealed record Ports(int Kasa, int Discovery, int Http)
{
    public static Ports Standard { get; } = new(9999, 20002, 80);

    public static Ports Any { get; } = new(0, 0, 0);
}

public sealed class SimulatedDevice : IAsyncDisposable
{
    private const byte ScrambleStart = 0xAB;
    private static readonly byte[] DiscoverySecret = [0x5A, 0x6B, 0x7C, 0x8D];

    private readonly int loginVersion;
    private readonly KasaBrain kasa;
    private readonly SmartBrain smart;
    private IPAddress address;
    private Ports ports;
    private CancellationTokenSource stop = new();
    private UdpClient? datagrams;
    private int searches;
    private readonly TaskCompletionSource answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TcpListener? stream;
    private HttpServer? http;

    public SimulatedDevice(DeviceFace face, Speech speech, IPAddress address, Ports ports, int loginVersion = 2)
    {
        Face = face;
        Speech = speech;
        this.address = address;
        this.ports = ports;
        this.loginVersion = loginVersion;
        kasa = new KasaBrain(face, Faults, Log);
        smart = new SmartBrain(face, Faults, Log);
        Open();
    }

    public DeviceFace Face { get; }

    public Speech Speech { get; }

    public Faults Faults { get; } = new();

    public DeviceLog Log { get; } = new();

    public Account Account { get; set; } = Account.Example;

    public int Searches => Volatile.Read(ref searches);

    public Task Answered => answered.Task;

    public Task AnswersAfter { get; set; } = Task.CompletedTask;

    public string? AnnouncedEncryption { get; set; }

    public IPEndPoint DiscoveryEndPoint => new(address, Speech == Speech.Kasa ? ports.Kasa : ports.Discovery);

    public int HttpPort => ports.Http;

    public void PowerOff()
    {
        stop.Cancel();
        datagrams?.Dispose();
        stream?.Stop();
        http?.Dispose();
        http = null;
    }

    public void PowerOn(IPAddress? newAddress = null, bool onNewHttpPort = false)
    {
        ports = onNewHttpPort ? ports with { Http = 0 } : ports;
        address = newAddress ?? address;
        stop = new CancellationTokenSource();
        Open();
    }

    private void Open()
    {
        if (Speech == Speech.Kasa)
        {
            stream = new TcpListener(address, ports.Kasa);
            stream.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            stream.Start();
            ports = ports with { Kasa = ((IPEndPoint)stream.LocalEndpoint).Port };
            datagrams = Bind(ports.Kasa);
            _ = AcceptAsync(stream, stop.Token);
            _ = AnswerDatagramsAsync(datagrams, AnswerKasaProbe, stop.Token);
            return;
        }

        var klap = new KlapDoor(loginVersion, () => Account, Faults, Log, Speech == Speech.KlapWithKasa ? kasa.Handle : smart.Handle);
        var passthrough = new PassthroughDoor(loginVersion, () => Account, Faults, Log, smart.Handle);
        http = new HttpServer(new IPEndPoint(address, ports.Http),
            ask => Faults.Hangs ? null : Speech == Speech.Passthrough ? passthrough.Answer(ask) : klap.Answer(ask));
        datagrams = Bind(ports.Discovery);
        ports = ports with { Http = http.Port, Discovery = ((IPEndPoint)datagrams.Client.LocalEndPoint!).Port };
        _ = AnswerDatagramsAsync(datagrams, AnswerDiscovery, stop.Token);
    }

    private UdpClient Bind(int port)
    {
        var client = new UdpClient(AddressFamily.InterNetwork);
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        client.Client.Bind(new IPEndPoint(address, port));
        return client;
    }

    private async Task AnswerDatagramsAsync(UdpClient client, Func<byte[], byte[]?> answer, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var probe = await client.ReceiveAsync(cancellationToken);
                if (!Faults.Hangs && answer(probe.Buffer) is { } reply)
                {
                    await AnswersAfter.WaitAsync(cancellationToken);
                    await client.SendAsync(reply, probe.RemoteEndPoint, cancellationToken);
                    answered.TrySetResult();
                }
            }
            catch (SocketException) when (!cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private byte[] AnswerKasaProbe(byte[] probe) => Scramble(Faults.Spoil(Encoding.UTF8.GetBytes(kasa.Handle(Encoding.UTF8.GetString(Unscramble(probe))))));

    public byte[]? AnswerDiscovery(byte[] probe)
    {
        if (probe.Length < 16 || !Checksum(probe).AsSpan().SequenceEqual(probe.AsSpan(12, 4)))
        {
            return null;
        }

        Interlocked.Increment(ref searches);
        var described = new JsonObject
        {
            ["result"] = new JsonObject
            {
                ["device_id"] = Convert.ToHexStringLower(SHA256.HashData(Face.Mac).AsSpan(0, 16)),
                ["owner"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Account.Email)).AsSpan(0, 16)),
                ["device_type"] = Speech == Speech.KlapWithKasa ? (Face.IsLight && !Face.IsDimmer ? "IOT.SMARTBULB" : "IOT.SMARTPLUGSWITCH") : Face.SmartType,
                ["device_model"] = Face.Model,
                ["ip"] = address.ToString(),
                ["mac"] = Face.MacText("-"),
                ["factory_default"] = false,
                ["is_support_iot_cloud"] = true,
                ["mgt_encrypt_schm"] = new JsonObject
                {
                    ["is_support_https"] = false,
                    ["encrypt_type"] = AnnouncedEncryption ?? (Speech == Speech.Passthrough ? "AES" : "KLAP"),
                    ["http_port"] = ports.Http,
                    ["lv"] = loginVersion,
                },
            },
            ["error_code"] = 0,
        };
        var body = Faults.Spoil(Encoding.UTF8.GetBytes(described.ToJsonString()));
        byte[] reply = [.. probe[..16], .. body];
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(4), (ushort)body.Length);
        Checksum(reply).CopyTo(reply, 12);
        return reply;
    }

    private static byte[] Checksum(byte[] packet)
    {
        var value = uint.MaxValue;
        foreach (var part in (byte[])[.. packet[..12], .. DiscoverySecret, .. packet[16..]])
        {
            value ^= part;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) == 1 ? (value >> 1) ^ 0xEDB88320 : value >> 1;
            }
        }

        var written = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(written, ~value);
        return written;
    }

    private async Task AcceptAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                _ = TalkAsync(await listener.AcceptTcpClientAsync(cancellationToken), cancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private async Task TalkAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var owned = client;
        try
        {
            var talk = client.GetStream();
            var length = new byte[4];
            while (true)
            {
                await talk.ReadExactlyAsync(length, cancellationToken);
                var asked = new byte[BinaryPrimitives.ReadInt32BigEndian(length)];
                await talk.ReadExactlyAsync(asked, cancellationToken);
                if (Faults.Hangs)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                var reply = Scramble(Faults.Spoil(Encoding.UTF8.GetBytes(kasa.Handle(Encoding.UTF8.GetString(Unscramble(asked))))));
                if (Faults.TakeDamage())
                {
                    reply = reply[..^5];
                }

                BinaryPrimitives.WriteInt32BigEndian(length, reply.Length);
                await talk.WriteAsync((byte[])[.. length, .. reply], cancellationToken);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private static byte[] Scramble(byte[] plain)
    {
        var scrambled = new byte[plain.Length];
        for (var at = 0; at < plain.Length; at++)
        {
            scrambled[at] = (byte)(plain[at] ^ (at == 0 ? ScrambleStart : scrambled[at - 1]));
        }

        return scrambled;
    }

    private static byte[] Unscramble(byte[] scrambled)
    {
        var plain = new byte[scrambled.Length];
        for (var at = 0; at < scrambled.Length; at++)
        {
            plain[at] = (byte)(scrambled[at] ^ (at == 0 ? ScrambleStart : scrambled[at - 1]));
        }

        return plain;
    }

    public ValueTask DisposeAsync()
    {
        PowerOff();
        stop.Dispose();
        return ValueTask.CompletedTask;
    }
}
