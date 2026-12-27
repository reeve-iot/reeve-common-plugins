using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Google.Protobuf;
using Reeve.Plugins.Cast.Protocol;

namespace Reeve.Plugins.Cast.Tests;

public enum MockDeviceAuth
{
    Certified,
    Uncertified,
    Silent,
}

public sealed class MockCastReceiver : IAsyncDisposable
{
    private static readonly Lazy<CastTestPki> UncertifiedPki = new(() => new CastTestPki(HashAlgorithmName.SHA256));

    private volatile MockDeviceAuth deviceAuth;
    private volatile CastTestPki certified = CastTestPki.Default;

    private static readonly string ReceiverStatusJson = JsonSerializer.Serialize(new
    {
        type = "RECEIVER_STATUS",
        status = new
        {
            applications = new[]
            {
                new
                {
                    appId = "233637DE",
                    displayName = "YouTube",
                    sessionId = "session-1",
                    transportId = "web-1",
                    statusText = "YouTube"
                }
            },
            volume = new { level = 0.5, muted = false }
        }
    });

    private static readonly string MediaStatusJson = JsonSerializer.Serialize(new
    {
        type = "MEDIA_STATUS",
        status = new[]
        {
            new
            {
                mediaSessionId = 1,
                playerState = "PLAYING",
                currentTime = 10.0,
                media = new
                {
                    duration = 200.0,
                    metadata = new { title = "T", artist = "A" }
                }
            }
        }
    });

    private readonly TcpListener listener;
    private readonly X509Certificate2 serverCert;
    private readonly ConcurrentBag<CastMessage> receivedMessages = new();
    private readonly List<TcpClient> clients = new();
    private readonly List<SslStream> connectedStreams = new();
    private readonly object clientsLock = new();

    private readonly SemaphoreSlim writeLock = new(1, 1);

    private CancellationTokenSource? cts;
    private Task? listenTask;

    private volatile bool stopResponding;

    private long lastSetVolumeLevelBits = -1L;

    public int Port { get; }
    internal Signal Received { get; } = new();
    public IReadOnlyCollection<CastMessage> ReceivedMessages => receivedMessages;
    public double? LastSetVolumeLevel
    {
        get
        {
            var bits = Interlocked.Read(ref lastSetVolumeLevelBits);
            return bits == -1L ? null : BitConverter.Int64BitsToDouble(bits);
        }
    }

    public MockCastReceiver(MockDeviceAuth deviceAuth = MockDeviceAuth.Certified, TimeSpan? tlsValidFor = null)
    {
        this.deviceAuth = deviceAuth;
        serverCert = CastTestPki.TlsCertificate(tlsValidFor ?? TimeSpan.FromDays(2));

        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Start()
    {
        cts = new CancellationTokenSource();
        listenTask = Task.Run(ListenLoopAsync);
    }

    public void StopResponding() => stopResponding = true;

    internal void BecomeAnotherDevice(MockDeviceAuth auth, CastTestPki? identity = null)
    {
        deviceAuth = auth;
        certified = identity ?? certified;
        lock (clientsLock)
        {
            foreach (var client in clients) client.Dispose();
            clients.Clear();
        }
    }

    public async Task SwitchAppToAsync(string displayName, string appId, string transportId)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = "RECEIVER_STATUS",
            status = new
            {
                applications = new[]
                {
                    new
                    {
                        appId,
                        displayName,
                        sessionId = "session-2",
                        transportId,
                        statusText = displayName
                    }
                },
                volume = new { level = 0.5, muted = false }
            }
        });

        SslStream[] streams;
        lock (clientsLock) streams = connectedStreams.ToArray();

        foreach (var ssl in streams)
        {
            try
            {
                await SendAsync(ssl, "urn:x-cast:com.google.cast.receiver",
                    destinationId: "sender-0", sourceId: "receiver-0",
                    json: json, ct: cts?.Token ?? default);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MockCastReceiver] SwitchAppToAsync send error: {ex.Message}");
            }
        }
    }

    private async Task ListenLoopAsync()
    {
        while (!cts!.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cts.Token);
                lock (clientsLock) clients.Add(client);
                _ = Task.Run(() => HandleClientAsync(client, cts.Token));
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Console.WriteLine($"[MockCastReceiver] AcceptTcpClientAsync error: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        SslStream? ssl = null;
        try
        {
            ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(serverCert, clientCertificateRequired: false,
                checkCertificateRevocation: false);

            lock (clientsLock) connectedStreams.Add(ssl);

            var lenBuf = new byte[4];
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(ssl, lenBuf, ct)) break;

                var len = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
                var body = new byte[len];
                if (!await ReadExactAsync(ssl, body, ct)) break;

                CastMessage msg;
                try { msg = CastMessage.Parser.ParseFrom(body); }
                catch (Exception ex)
                {
                    Console.WriteLine($"[MockCastReceiver] Parse error: {ex.Message}");
                    continue;
                }

                receivedMessages.Add(msg);
                Received.Raise();
                Console.WriteLine($"[MockCastReceiver] Got ns={msg.Namespace} src={msg.SourceId} dst={msg.DestinationId} payload={msg.PayloadUtf8[..Math.Min(120, msg.PayloadUtf8.Length)]}");

                await HandleMessageAsync(ssl, msg, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[MockCastReceiver] Client handler error: {ex.Message}");
        }
        finally
        {
            if (ssl is not null)
                lock (clientsLock) connectedStreams.Remove(ssl);
            ssl?.Dispose();
            tcp.Dispose();
        }
    }

    private async Task HandleMessageAsync(SslStream ssl, CastMessage msg, CancellationToken ct)
    {
        if (stopResponding) return;

        var msgType = GetMessageType(msg.PayloadUtf8);

        switch (msg.Namespace)
        {
            case "urn:x-cast:com.google.cast.tp.deviceauth":
                await AnswerDeviceAuthAsync(ssl, msg, ct);
                return;

            case "urn:x-cast:com.google.cast.tp.connection":
                return;

            case "urn:x-cast:com.google.cast.tp.heartbeat":
                if (msgType == "PING")
                    await SendAsync(ssl, "urn:x-cast:com.google.cast.tp.heartbeat",
                        destinationId: msg.SourceId, sourceId: "receiver-0",
                        json: """{"type":"PONG"}""", ct);
                return;

            case "urn:x-cast:com.google.cast.receiver":
                if (msgType == "GET_STATUS")
                {
                    await SendAsync(ssl, "urn:x-cast:com.google.cast.receiver",
                        destinationId: msg.SourceId, sourceId: "receiver-0",
                        json: ReceiverStatusJson, ct);
                }
                else if (msgType == "SET_VOLUME")
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(msg.PayloadUtf8);
                        if (doc.RootElement.TryGetProperty("volume", out var vol)
                            && vol.TryGetProperty("level", out var lvl)
                            && lvl.ValueKind == JsonValueKind.Number)
                        {
                            var level = lvl.GetDouble();
                            Interlocked.Exchange(ref lastSetVolumeLevelBits, BitConverter.DoubleToInt64Bits(level));
                            Console.WriteLine($"[MockCastReceiver] SET_VOLUME level={level}");

                            var updatedReceiverStatus = JsonSerializer.Serialize(new
                            {
                                type = "RECEIVER_STATUS",
                                status = new
                                {
                                    applications = new[]
                                    {
                                        new
                                        {
                                            appId = "233637DE",
                                            displayName = "YouTube",
                                            sessionId = "session-1",
                                            transportId = "web-1",
                                            statusText = "YouTube"
                                        }
                                    },
                                    volume = new { level, muted = false }
                                }
                            });
                            await SendAsync(ssl, "urn:x-cast:com.google.cast.receiver",
                                destinationId: msg.SourceId, sourceId: "receiver-0",
                                json: updatedReceiverStatus, ct);
                        }
                    }
                    catch (JsonException) { }
                }
                return;

            case "urn:x-cast:com.google.cast.media":
                if (msgType == "GET_STATUS" && msg.DestinationId == "web-1")
                {
                    await SendAsync(ssl, "urn:x-cast:com.google.cast.media",
                        destinationId: msg.SourceId, sourceId: msg.DestinationId,
                        json: MediaStatusJson, ct);
                }
                return;
        }
    }

    private static string? GetMessageType(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task AnswerDeviceAuthAsync(SslStream ssl, CastMessage msg, CancellationToken ct)
    {
        var pki = deviceAuth switch
        {
            MockDeviceAuth.Certified => certified,
            MockDeviceAuth.Uncertified => UncertifiedPki.Value,
            _ => null,
        };
        if (pki is null) return;

        var challenge = DeviceAuthMessage.Parser.ParseFrom(msg.PayloadBinary).Challenge;
        var reply = pki.Respond(challenge.SenderNonce.Span, serverCert);
        await WriteFrameAsync(ssl, new CastMessage
        {
            ProtocolVersion = CastMessage.Types.ProtocolVersion.Castv210,
            SourceId = "receiver-0",
            DestinationId = msg.SourceId,
            Namespace = msg.Namespace,
            PayloadType = CastMessage.Types.PayloadType.Binary,
            PayloadBinary = reply.ToByteString(),
        }, ct);
    }

    private Task SendAsync(SslStream ssl, string ns, string destinationId, string sourceId, string json, CancellationToken ct)
    {
        Console.WriteLine($"[MockCastReceiver] Sending ns={ns} dst={destinationId} payload={json[..Math.Min(120, json.Length)]}");

        return WriteFrameAsync(ssl, new CastMessage
        {
            ProtocolVersion = CastMessage.Types.ProtocolVersion.Castv210,
            SourceId = sourceId,
            DestinationId = destinationId,
            Namespace = ns,
            PayloadType = CastMessage.Types.PayloadType.String,
            PayloadUtf8 = json,
        }, ct);
    }

    private async Task WriteFrameAsync(SslStream ssl, CastMessage msg, CancellationToken ct)
    {
        var body = msg.ToByteArray();
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)body.Length);
        body.CopyTo(frame, 4);

        await writeLock.WaitAsync(ct);
        try
        {
            await ssl.WriteAsync(frame, ct);
            await ssl.FlushAsync(ct);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buf, CancellationToken ct)
    {
        var read = 0;
        while (read < buf.Length)
        {
            int n;
            try { n = await stream.ReadAsync(buf.AsMemory(read), ct); }
            catch (OperationCanceledException) { throw; }
            catch { return false; }

            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (cts is not null)
        {
            await cts.CancelAsync();
            cts.Dispose();
        }

        if (listenTask is not null)
        {
            try { await listenTask; }
            catch { }
        }

        listener.Stop();

        lock (clientsLock)
        {
            foreach (var c in clients) { try { c.Dispose(); } catch { } }
        }

        writeLock.Dispose();
        serverCert.Dispose();
    }
}
