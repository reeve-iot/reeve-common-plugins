#pragma warning disable CS0612
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Reeve.Plugins.ESPHome;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed record MockSwitch(uint Key, string ObjectId, string Name, bool InitiallyOn = true, bool ReportsOnSubscribe = true);

public sealed class MockESPHomeServer : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly ConcurrentBag<TcpClient> clients = new();
    private readonly ConcurrentBag<IMessage> receivedMessages = new();
    private readonly bool bluetoothProxy;
    private readonly bool rawAdvertisements;
    private readonly bool includeUnknownEntity;
    private readonly uint apiVersionMinor;
    private readonly bool stallAfterHello;
    private readonly byte[]? bytesOnAccept;
    private readonly bool closeOnHello;
    private readonly bool answerNothing;
    private readonly bool rejectPassword;
    private readonly TaskCompletionSource acceptBytesWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentBag<MockPeer> peers = new();
    private readonly byte[]? noisePsk;
    private int connectionsAccepted;
    private int plaintextAttempts;
    private int encryptedAttempts;
    private int handshakesCompleted;
    private int handshakesRejected;
    private readonly System.Collections.Concurrent.ConcurrentQueue<long> rejectionTimestamps = new();
    private CancellationTokenSource? cts;
    private Task? listenTask;

    public int Port { get; }

    private readonly bool deepSleep;
    private TaskCompletionSource? listingGate;

    public TaskCompletionSource HoldNextListing()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listingGate = gate;
        return gate;
    }

    private CancellationTokenSource? heldListing;

    public bool RestartsUnfinishedListing { get; set; }

    public IReadOnlyList<MockSwitch> Switches { get; set; } = [new MockSwitch(101, "relay1", "Relay 1")];
    public ListEntitiesLockResponse? Lock { get; set; }
    public IReadOnlyCollection<IMessage> ReceivedMessages => receivedMessages;

    public Task AcceptBytesWritten => acceptBytesWritten.Task;

    public int ConnectionsAccepted => Volatile.Read(ref connectionsAccepted);
    public int PlaintextAttempts => Volatile.Read(ref plaintextAttempts);
    public int EncryptedAttempts => Volatile.Read(ref encryptedAttempts);
    public int HandshakesCompleted => Volatile.Read(ref handshakesCompleted);
    public int HandshakesRejected => Volatile.Read(ref handshakesRejected);
    public long[] RejectionTimestamps => rejectionTimestamps.ToArray();
    public string NodeName { get; set; } = "mock-device";
    public string NodeMac { get; set; } = "a4cf12ab34cd";
    public TimeSpan HandshakeDelay { get; set; } = TimeSpan.Zero;

    public MockESPHomeServer(bool bluetoothProxy = false, bool includeUnknownEntity = false, uint apiVersionMinor = 10,
        bool stallAfterHello = false, byte[]? bytesOnAccept = null, bool closeOnHello = false, bool answerNothing = false,
        bool rejectPassword = false, byte[]? noisePsk = null, bool deepSleep = false, bool rawAdvertisements = true)
    {
        this.deepSleep = deepSleep;
        this.noisePsk = noisePsk;
        this.bytesOnAccept = bytesOnAccept;
        this.closeOnHello = closeOnHello;
        this.answerNothing = answerNothing;
        this.rejectPassword = rejectPassword;
        this.stallAfterHello = stallAfterHello;
        this.bluetoothProxy = bluetoothProxy;
        this.rawAdvertisements = rawAdvertisements;
        this.includeUnknownEntity = includeUnknownEntity;
        this.apiVersionMinor = apiVersionMinor;
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public Task PushBleAdvertisementAsync(BluetoothLERawAdvertisement advert, CancellationToken ct = default) =>
        PushBleRawAdvertisementsAsync(new BluetoothLERawAdvertisementsResponse { Advertisements = { advert } }, ct);

    public async Task PushBleRawAdvertisementsAsync(BluetoothLERawAdvertisementsResponse batch, CancellationToken ct = default)
    {
        foreach (var peer in peers)
        {
            await SendMessageAsync(peer, batch, 93, ct);
        }
    }

    public async Task PushRawBytesAsync(byte[] bytes, CancellationToken ct = default)
    {
        foreach (var peer in peers)
        {
            await peer.Stream.WriteAsync(bytes, ct);
        }
    }

    public void DropConnections()
    {
        while (clients.TryTake(out var client)) client.Dispose();
        while (peers.TryTake(out _)) { }
    }

    public async Task PushSwitchStateAsync(uint key, bool state, CancellationToken ct = default)
    {
        foreach (var peer in peers)
        {
            await SendMessageAsync(peer, new SwitchStateResponse { Key = key, State = state }, 26, ct);
        }
    }

    public async Task PushSensorStateAsync(uint key, float state, CancellationToken ct = default)
    {
        foreach (var peer in peers)
        {
            await SendMessageAsync(peer, new SensorStateResponse { Key = key, State = state }, 25, ct);
        }
    }

    public void Start(CancellationToken cancellationToken = default)
    {
        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        listenTask = Task.Run(ListenLoopAsync, cts.Token);
    }

    private async Task ListenLoopAsync()
    {
        while (!cts!.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cts.Token);
                clients.Add(client);
                _ = Task.Run(() => HandleClientAsync(client));
            }
            catch (OperationCanceledException) { }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        var stream = client.GetStream();
        var token = cts!.Token;
        Interlocked.Increment(ref connectionsAccepted);

        try
        {
            if (bytesOnAccept is { } preamble)
            {
                await stream.WriteAsync(preamble, token);
                acceptBytesWritten.TrySetResult();
            }

            var first = new byte[1];
            if (await stream.ReadAsync(first, token) != 1) return;
            if (first[0] == 0x00) Interlocked.Increment(ref plaintextAttempts);
            else Interlocked.Increment(ref encryptedAttempts);

            MockPeer peer;
            if (noisePsk is null)
            {
                if (first[0] != 0x00)
                {
                    await stream.WriteAsync((byte[])[0x00, .. Encoding.ASCII.GetBytes("Bad indicator byte")], token);
                    client.Dispose();
                    return;
                }

                peer = new MockPeer(stream, new PlaintextFramer(alreadyReadIndicator: true));
            }
            else
            {
                var accepted = await AcceptNoiseAsync(stream, first[0], token);
                if (accepted is null)
                {
                    client.Dispose();
                    return;
                }

                peer = accepted;
            }

            peers.Add(peer);

            while (!token.IsCancellationRequested)
            {
                if (await peer.Framer.ReadAsync(stream, token) is not { } frame)
                {
                    Console.WriteLine("[MockServer] Failed to read a frame");
                    break;
                }

                var (messageType, messageBytes) = frame;

                Console.WriteLine($"[MockServer] Received message type {messageType}, length {messageBytes.Length}");

                var message = ParseReceivedMessage((int)messageType, messageBytes);
                if (message != null) receivedMessages.Add(message);

                if (closeOnHello && messageType == 1)
                {
                    client.Dispose();
                    break;
                }

                if (answerNothing) continue;

                if (messageType == 1)
                {
                    await SendMessageAsync(peer, new HelloResponse
                    {
                        ApiVersionMajor = 1,
                        ApiVersionMinor = apiVersionMinor,
                        ServerInfo = "Mock ESPHome",
                        Name = NodeName
                    }, 2, token);
                }
                else if (messageType == 3 && apiVersionMinor < 15)
                {
                    Console.WriteLine("[MockServer] Handling AuthenticationRequest");
                    await SendMessageAsync(peer, new AuthenticationResponse { InvalidPassword = rejectPassword }, 4, token);
                }
                else if (messageType == 7)
                {
                    await SendMessageAsync(peer, new PingResponse(), 8, token);
                }
                else if (stallAfterHello)
                {
                    Console.WriteLine("[MockServer] Stalling: ignoring message type " + messageType);
                }
                else if (messageType == 9)
                {
                    await SendMessageAsync(peer, new DeviceInfoResponse
                    {
                        Name = "mock-device",
                        FriendlyName = "Mock ESPHome Device",
                        MacAddress = "00:11:22:33:44:55",
                        EsphomeVersion = "2024.1.0",
                        BluetoothProxyFeatureFlags = bluetoothProxy ? (rawAdvertisements ? 0x21u : 0x01u) : 0u,
                        HasDeepSleep = deepSleep
                    }, 10, token);
                }
                else if (messageType == 11)
                {
                    if (RestartsUnfinishedListing && Interlocked.Exchange(ref heldListing, null) is { } restarted) restarted.Cancel();
                    if (Interlocked.Exchange(ref listingGate, null) is { } gate)
                    {
                        var held = heldListing = new CancellationTokenSource();
                        _ = Task.Run(async () =>
                        {
                            try { await gate.Task.WaitAsync(held.Token); }
                            catch (OperationCanceledException) { return; }
                            await SendEntityListAsync(peer, token);
                        });
                    }
                    else
                    {
                        await SendEntityListAsync(peer, token);
                    }
                }
                else if (messageType == 20)
                {
                    foreach (var sw in Switches.Where(sw => sw.ReportsOnSubscribe))
                    {
                        await SendMessageAsync(peer, new SwitchStateResponse
                        {
                            Key = sw.Key,
                            State = sw.InitiallyOn
                        }, 26, token);
                    }

                    await SendMessageAsync(peer, new SensorStateResponse
                    {
                        Key = 102,
                        State = 21.5f
                    }, 25, token);

                    await SendMessageAsync(peer, new ClimateStateResponse
                    {
                        Key = 103,
                        CurrentTemperature = 20.5f,
                        TargetTemperature = 22.0f
                    }, 47, token);

                    if (Lock is { } lockEntity)
                    {
                        await SendMessageAsync(peer, new LockStateResponse { Key = lockEntity.Key, State = LockState.Locked }, 59, token);
                    }
                }
            }
        }
        catch (Exception) { }
    }

    private async Task SendEntityListAsync(MockPeer peer, CancellationToken token)
    {
        foreach (var sw in Switches)
        {
            await SendMessageAsync(peer, new ListEntitiesSwitchResponse
            {
                ObjectId = sw.ObjectId,
                Key = sw.Key,
                Name = sw.Name
            }, 17, token);
        }

        await SendMessageAsync(peer, new ListEntitiesSensorResponse
        {
            ObjectId = "temp1",
            Key = 102,
            Name = "Temperature",
            DeviceClass = "temperature",
            UnitOfMeasurement = "°C"
        }, 16, token);

        await SendMessageAsync(peer, new ListEntitiesClimateResponse
        {
            ObjectId = "thermostat1",
            Key = 103,
            Name = "Thermostat",
            SupportsCurrentTemperature = true,
            FeatureFlags = 1,
            SupportedModes = { ClimateMode.Off, ClimateMode.Heat },
        }, 46, token);

        if (includeUnknownEntity)
        {
            await SendMessageAsync(peer, new ListEntitiesBinarySensorResponse
            {
                ObjectId = "reset_button",
                Key = 104,
                Name = "Reset Button"
            }, 12, token);
        }

        if (Lock is { } lockEntity)
        {
            await SendMessageAsync(peer, lockEntity, 58, token);
        }

        await SendMessageAsync(peer, new ListEntitiesDoneResponse(), 19, token);
    }

    private static IMessage? ParseReceivedMessage(int type, byte[] data) => type switch
    {
        1 => HelloRequest.Parser.ParseFrom(data),
        3 => AuthenticationRequest.Parser.ParseFrom(data),
        7 => PingRequest.Parser.ParseFrom(data),
        9 => DeviceInfoRequest.Parser.ParseFrom(data),
        11 => ListEntitiesRequest.Parser.ParseFrom(data),
        20 => SubscribeStatesRequest.Parser.ParseFrom(data),
        33 => SwitchCommandRequest.Parser.ParseFrom(data),
        60 => LockCommandRequest.Parser.ParseFrom(data),
        66 => SubscribeBluetoothLEAdvertisementsRequest.Parser.ParseFrom(data),
        _ => null
    };

    private async Task<MockPeer?> AcceptNoiseAsync(NetworkStream stream, byte indicator, CancellationToken token)
    {
        if (indicator != NoiseFramer.Indicator)
        {
            await stream.WriteAsync(NoiseFramer.Frame([0x01, .. Encoding.ASCII.GetBytes("Bad indicator byte")]), token);
            return null;
        }

        var clientHello = await NoiseFramer.ReadBodyAsync(stream, token);
        var handshake = await NoiseFramer.ReadFrameAsync(stream, token);
        await Task.Delay(HandshakeDelay, token);
        await stream.WriteAsync(NoiseFramer.Frame([0x01, .. Encoding.ASCII.GetBytes(NodeName), 0x00, .. Encoding.ASCII.GetBytes(NodeMac), 0x00]), token);

        byte[] prologue = [.. "NoiseAPIInit"u8, (byte)(clientHello.Length >> 8), (byte)clientHello.Length, .. clientHello];
        var responder = new NoiseTestResponder(noisePsk!, prologue);
        try
        {
            if (handshake.Length == 0 || handshake[0] != 0x00) throw new CryptographicException("bad handshake byte");
            responder.ReadMessage1(handshake.AsSpan(1));
        }
        catch (CryptographicException)
        {
            rejectionTimestamps.Enqueue(System.Diagnostics.Stopwatch.GetTimestamp());
            Interlocked.Increment(ref handshakesRejected);
            await stream.WriteAsync(NoiseFramer.Frame([0x01, .. Encoding.ASCII.GetBytes("Handshake MAC failure")]), token);
            return null;
        }

        await stream.WriteAsync(NoiseFramer.Frame([0x00, .. responder.WriteMessage2()]), token);
        var (receive, send) = responder.Split();
        Interlocked.Increment(ref handshakesCompleted);
        return new MockPeer(stream, new NoiseFramer(receive, send));
    }

    private async Task SendMessageAsync(MockPeer peer, IMessage message, uint type, CancellationToken cancellationToken)
    {
        Console.WriteLine($"[MockServer] Sending message {message.GetType().Name} (type {type})");
        await peer.SendAsync(type, message.ToByteArray(), cancellationToken);
    }

    private sealed class MockPeer(NetworkStream stream, MockFramer framer)
    {
        private readonly SemaphoreSlim writeLock = new(1, 1);

        public NetworkStream Stream { get; } = stream;
        public MockFramer Framer { get; } = framer;

        public async Task SendAsync(uint type, byte[] payload, CancellationToken ct)
        {
            await writeLock.WaitAsync(ct);
            try
            {
                await Stream.WriteAsync(Framer.Encode(type, payload), ct);
            }
            finally
            {
                writeLock.Release();
            }
        }
    }

    private abstract class MockFramer
    {
        public abstract Task<(uint Type, byte[] Payload)?> ReadAsync(Stream stream, CancellationToken ct);
        public abstract byte[] Encode(uint type, byte[] payload);
    }

    private sealed class PlaintextFramer(bool alreadyReadIndicator) : MockFramer
    {
        private bool indicatorPending = alreadyReadIndicator;

        public override async Task<(uint Type, byte[] Payload)?> ReadAsync(Stream stream, CancellationToken ct)
        {
            if (!indicatorPending)
            {
                var headerByte = new byte[1];
                if (await stream.ReadAsync(headerByte, ct) != 1) return null;
            }

            indicatorPending = false;
            var length = await ReadVarIntAsync(stream, ct);
            var messageType = await ReadVarIntAsync(stream, ct);
            var messageBytes = new byte[length];
            var totalRead = 0;
            while (totalRead < length)
            {
                var read = await stream.ReadAsync(messageBytes.AsMemory(totalRead, (int)length - totalRead), ct);
                if (read == 0) return null;
                totalRead += read;
            }

            return (messageType, messageBytes);
        }

        public override byte[] Encode(uint type, byte[] payload)
        {
            using var ms = new MemoryStream();
            ms.WriteByte(0x00);
            WriteVarInt(ms, (uint)payload.Length);
            WriteVarInt(ms, type);
            ms.Write(payload);
            return ms.ToArray();
        }

        private static async Task<uint> ReadVarIntAsync(Stream stream, CancellationToken cancellationToken)
        {
            uint result = 0;
            int shift = 0;
            while (true)
            {
                var b = new byte[1];
                if (await stream.ReadAsync(b, cancellationToken) != 1) throw new EndOfStreamException();
                result |= (uint)(b[0] & 0x7F) << shift;
                if ((b[0] & 0x80) == 0) break;
                shift += 7;
            }
            return result;
        }

        private static void WriteVarInt(Stream stream, uint value)
        {
            while (value >= 0x80)
            {
                stream.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }
            stream.WriteByte((byte)value);
        }
    }

    private sealed class NoiseFramer(NoiseTestResponder.TestCipher receive, NoiseTestResponder.TestCipher send) : MockFramer
    {
        public const byte Indicator = 0x01;

        public override async Task<(uint Type, byte[] Payload)?> ReadAsync(Stream stream, CancellationToken ct)
        {
            var plaintext = receive.Open(await ReadFrameAsync(stream, ct));
            var type = BinaryPrimitives.ReadUInt16BigEndian(plaintext);
            var length = BinaryPrimitives.ReadUInt16BigEndian(plaintext.AsSpan(2));
            return (type, plaintext.AsSpan(4, length).ToArray());
        }

        public override byte[] Encode(uint type, byte[] payload)
        {
            var plaintext = new byte[4 + payload.Length];
            BinaryPrimitives.WriteUInt16BigEndian(plaintext, (ushort)type);
            BinaryPrimitives.WriteUInt16BigEndian(plaintext.AsSpan(2), (ushort)payload.Length);
            payload.CopyTo(plaintext, 4);
            return Frame(send.Seal(plaintext));
        }

        public static byte[] Frame(byte[] body) =>
            [Indicator, (byte)(body.Length >> 8), (byte)body.Length, .. body];

        public static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken ct)
        {
            var indicator = new byte[1];
            await stream.ReadExactlyAsync(indicator, ct);
            if (indicator[0] != Indicator) throw new IOException($"Unexpected indicator 0x{indicator[0]:X2}");
            return await ReadBodyAsync(stream, ct);
        }

        public static async Task<byte[]> ReadBodyAsync(Stream stream, CancellationToken ct)
        {
            var length = new byte[2];
            await stream.ReadExactlyAsync(length, ct);
            var body = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
            await stream.ReadExactlyAsync(body, ct);
            return body;
        }
    }

    public async ValueTask DisposeAsync()
    {
        cts?.Cancel();
        try
        {
            if (listenTask != null) await listenTask;
        }
        catch (OperationCanceledException) when (cts?.IsCancellationRequested == true)
        {
        }
        finally
        {
            listener.Stop();
            foreach (var client in clients) client.Dispose();
        }
    }
}
