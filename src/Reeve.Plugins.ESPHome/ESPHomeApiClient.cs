using System.Net.Sockets;
using Google.Protobuf;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.ESPHome;

public sealed partial class ESPHomeApiClient : IAsyncDisposable
{
    private readonly string host;
    private readonly int port;
    private readonly ILogger logger;
    private readonly Func<CancellationToken, Task<byte[]?>>? encryptionKey;
    private readonly string? expectedMac;
    private volatile Connection? current;
    private CancellationTokenSource? cts;
    private Task? connectionLoop;
    private CancellationTokenSource? backoffCts;
    private int wakeRequested;
    private int keyChanges;
    private CancellationTokenSource? attemptCts;
    private volatile bool encryptionAdvertised;
    private volatile bool encryptionLearned;
    private volatile ApiEncryptionStatus encryptionStatus;

    private bool isConnected;

    public event Func<IMessage, int, CancellationToken, Task>? OnMessageReceived;
    public event Action? OnConnected;

    public event Action? OnDisconnected;
    public event Action? OnAuthenticationFailed;

    private int generation;

    public int Generation => Volatile.Read(ref generation);

    public bool IsConnected => isConnected;

    public ApiEncryptionStatus EncryptionStatus => encryptionStatus;

    public bool EncryptionRequired => encryptionAdvertised || encryptionLearned;

    public bool IsEncrypted => current?.Transport is NoiseFrameTransport;

    internal TimeSpan EncryptionHandshakeTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public ESPHomeApiClient(string host, int port, ILogger logger)
        : this(host, port, logger, encryptionKey: null)
    {
    }

    internal ESPHomeApiClient(string host, int port, ILogger logger,
        Func<CancellationToken, Task<byte[]?>>? encryptionKey, bool encryptionAdvertised = false, string? expectedMac = null)
    {
        this.host = host;
        this.port = port;
        this.logger = logger;
        this.encryptionKey = encryptionKey;
        this.expectedMac = expectedMac is null ? null : NormalizeMac(expectedMac);
        this.encryptionAdvertised = encryptionAdvertised;
    }

    public void SetEncryptionAdvertised(bool advertised)
    {
        if (encryptionAdvertised == advertised) return;
        encryptionAdvertised = advertised;
        if (!advertised) Wake();
    }

    public void ApplyEncryptionKeyChange(bool keyRemoved)
    {
        if (keyRemoved) encryptionLearned = false;
        Interlocked.Increment(ref keyChanges);
        Wake();
        try
        {
            Volatile.Read(ref attemptCts)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        DropConnection();
    }

    internal static ApiTransportChoice ChooseTransport(bool hasKey, bool advertised, bool learned) =>
        hasKey ? ApiTransportChoice.Encrypted
        : advertised || learned ? ApiTransportChoice.WaitForKey
        : ApiTransportChoice.Plaintext;

    internal static string NormalizeMac(string mac) =>
        new(mac.Where(char.IsAsciiHexDigit).Select(char.ToLowerInvariant).ToArray());

    private void Wake()
    {
        Interlocked.Exchange(ref wakeRequested, 1);
        try
        {
            Volatile.Read(ref backoffCts)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectionLoop = Task.Run(() => RunConnectionLoopAsync(cts.Token), cts.Token);
        return Task.CompletedTask;
    }

    private async Task RunConnectionLoopAsync(CancellationToken token)
    {
        var backoffMs = InitialBackoffMs;

        while (!token.IsCancellationRequested)
        {
            var outcome = await RunAttemptAsync(token);

            if (token.IsCancellationRequested) break;
            if (outcome.Framed) backoffMs = InitialBackoffMs;
            if (outcome.Failure != null)
            {
                logger.LogWarning("[ESPHome:{Host}] Connection lost or failed: {Message}. Reconnecting in {Backoff}ms...", host, outcome.Failure, backoffMs);
            }

            if (ConsumeWakeRequest())
            {
                backoffMs = InitialBackoffMs;
                continue;
            }

            if (!await WaitBeforeReconnectAsync(backoffMs, token)) break;

            if (ConsumeWakeRequest())
            {
                backoffMs = InitialBackoffMs;
                continue;
            }

            backoffMs = Math.Min(backoffMs * 2, MaxBackoffMs);
        }
    }

    private const int InitialBackoffMs = 1000;
    private const int MaxBackoffMs = 60000;

    private readonly record struct AttemptOutcome(string? Failure, bool Framed);

    private sealed class AttemptState
    {
        public TcpClient? Tcp { get; set; }

        public Connection? Connection { get; set; }
    }

    private bool ConsumeWakeRequest() => Interlocked.Exchange(ref wakeRequested, 0) == 1;

    private async Task<bool> WaitBeforeReconnectAsync(int backoffMs, CancellationToken token)
    {
        using var delay = CancellationTokenSource.CreateLinkedTokenSource(token);
        Volatile.Write(ref backoffCts, delay);
        try
        {
            if (Volatile.Read(ref wakeRequested) == 0)
            {
                await Task.Delay(backoffMs, delay.Token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Volatile.Write(ref backoffCts, null);
        }

        return true;
    }

    private async Task<AttemptOutcome> RunAttemptAsync(CancellationToken token)
    {
        var state = new AttemptState();
        string? failure = null;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        Volatile.Write(ref attemptCts, attempt);
        var keyGeneration = Volatile.Read(ref keyChanges);
        try
        {
            failure = await ConnectAndRunAsync(state, attempt, keyGeneration);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            failure = "The encryption key changed; reconnecting";
        }
        catch (ApiKeyUnavailableException ex)
        {
            failure = ex.Message;
            encryptionStatus = ApiEncryptionStatus.KeyUnavailable;
        }
        catch (ApiEncryptionException ex)
        {
            failure = ex.Message;
            RecordEncryptionFailure(ex);
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }
        finally
        {
            Interlocked.CompareExchange(ref attemptCts, null, attempt);
            state.Tcp?.Dispose();
            CleanupConnection();
        }

        return new AttemptOutcome(failure, state.Connection?.Framed == true);
    }

    private void RecordEncryptionFailure(ApiEncryptionException ex)
    {
        switch (ex.Status)
        {
            case ApiEncryptionStatus.KeyRequired:
                encryptionLearned = true;
                break;
            case ApiEncryptionStatus.NotEnabledOnNode:
                encryptionLearned = false;
                encryptionAdvertised = false;
                encryptionStatus = ex.Status;
                break;
            default:
                encryptionStatus = ex.Status;
                break;
        }
    }

    private async Task<string?> ConnectAndRunAsync(AttemptState state, CancellationTokenSource attempt, int keyGeneration)
    {
        var key = encryptionKey is null ? null : await encryptionKey(attempt.Token);
        var choice = ChooseTransport(key is not null, encryptionAdvertised, encryptionLearned);
        if (choice == ApiTransportChoice.WaitForKey)
        {
            if (encryptionStatus != ApiEncryptionStatus.KeyRequired)
            {
                encryptionStatus = ApiEncryptionStatus.KeyRequired;
                logger.LogWarning("[ESPHome:{Host}] The node requires API encryption and no encryption key is set for it; not connecting until one is.", host);
            }

            return null;
        }

        if (encryptionStatus is ApiEncryptionStatus.KeyRequired or ApiEncryptionStatus.KeyUnavailable)
        {
            encryptionStatus = ApiEncryptionStatus.None;
        }

        LogConnecting(logger, host, choice == ApiTransportChoice.Encrypted ? "encrypted" : "plaintext");
        var tcp = new TcpClient();
        state.Tcp = tcp;
        await tcp.ConnectAsync(host, port, attempt.Token);
        var stream = tcp.GetStream();
        var transport = choice == ApiTransportChoice.Encrypted
            ? await EncryptAsync(stream, key!, attempt.Token)
            : new PlaintextFrameTransport(stream);
        if (Volatile.Read(ref keyChanges) != keyGeneration)
        {
            transport.Dispose();
            await attempt.CancelAsync();
            attempt.Token.ThrowIfCancellationRequested();
        }

        var connection = new Connection(tcp, stream, transport, Interlocked.Increment(ref generation));
        state.Connection = connection;
        encryptionStatus = ApiEncryptionStatus.None;
        current = connection;
        isConnected = true;
        OnConnected?.Invoke();

        await RunConnectionAsync(connection, attempt.Token);
        if (!connection.Framed) return "The connection ended before the node sent a complete message";
        if (transport is PlaintextFrameTransport)
        {
            encryptionLearned = false;
            encryptionAdvertised = false;
        }

        return null;
    }

    private async Task<ApiFrameTransport> EncryptAsync(NetworkStream stream, byte[] key, CancellationToken token)
    {
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshakeCts.CancelAfter(EncryptionHandshakeTimeout);
        try
        {
            var transport = await NoiseFrameTransport.HandshakeAsync(stream, key, handshakeCts.Token);
            if (expectedMac is { Length: > 0 } expected && transport.NodeMac is { Length: > 0 } reported
                && NormalizeMac(reported) != expected)
            {
                transport.Dispose();
                throw new ApiEncryptionException(ApiEncryptionStatus.NodeMismatch,
                    $"The node at {host} identifies as {transport.NodeMac}, not the expected node");
            }

            LogEncryptedSessionEstablished(logger, host, transport.NodeName ?? "(unnamed)");
            return transport;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"The encryption handshake did not complete within {EncryptionHandshakeTimeout.TotalSeconds:0}s");
        }
    }

    private async Task RunConnectionAsync(Connection connection, CancellationToken token)
    {
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var receiveTask = ReceiveLoopAsync(connection, loopCts.Token);
        var pingTask = PingLoopAsync(connection, loopCts.Token);
        try
        {
            await TryWriteMessageAsync(connection, new HelloRequest
            {
                ClientInfo = "Reeve Native Plugin",
                ApiVersionMajor = 1,
                ApiVersionMinor = 10
            }, token);

            var completedTask = await Task.WhenAny(receiveTask, pingTask);
            await completedTask;
        }
        finally
        {
            await loopCts.CancelAsync();
        }
    }

    public void DropConnection()
    {
        current?.Close();
    }

    private void CleanupConnection()
    {
        var wasConnected = isConnected;
        isConnected = false;
        var connection = Interlocked.Exchange(ref current, null);
        connection?.Close();
        connection?.Transport.Dispose();

        if (wasConnected)
        {
            OnDisconnected?.Invoke();
        }
    }

    private async Task PingLoopAsync(Connection connection, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(15000, token);

                var lastMessageTicks = connection.LastMessageTicks;
                if (lastMessageTicks != 0 &&
                    DateTimeOffset.UtcNow.UtcTicks - lastMessageTicks > TimeSpan.FromSeconds(60).Ticks)
                {
                    logger.LogWarning("[ESPHome:{Host}] No message received for 60s, timed out", host);
                    break;
                }

                if (!await TryWriteMessageAsync(connection, new PingRequest(), token)) break;
            }
        }
        catch (OperationCanceledException) { }
    }

    public async Task SendMessageAsync(IMessage message, CancellationToken cancellationToken)
    {
        var connection = current;
        if (connection == null || !isConnected) throw new InvalidOperationException("Not connected");
        await WriteMessageAsync(connection, message, cancellationToken);
    }

    private static ValueTask WriteMessageAsync(Connection connection, IMessage message, CancellationToken cancellationToken) =>
        connection.Transport.WriteAsync(GetMessageType(message), message.ToByteArray(), cancellationToken);

    private static async Task<bool> TryWriteMessageAsync(Connection connection, IMessage message, CancellationToken token)
    {
        try
        {
            await WriteMessageAsync(connection, message, token);
            return true;
        }
        catch (Exception ex) when (EndedByTeardown(ex, connection, token))
        {
            return false;
        }
    }

    private static async ValueTask<ApiFrame?> ReadFrameAsync(Connection connection, CancellationToken token)
    {
        try
        {
            return await connection.Transport.ReadAsync(token);
        }
        catch (Exception ex) when (EndedByTeardown(ex, connection, token))
        {
            return null;
        }
    }

    private static bool EndedByTeardown(Exception ex, Connection connection, CancellationToken token) =>
        ex is ObjectDisposedException or (IOException and not ApiFramingException)
        && (token.IsCancellationRequested || connection.Closed);

    private async Task ReceiveLoopAsync(Connection connection, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (await ReadFrameAsync(connection, token) is not { } frame) break;

                connection.LastMessageTicks = DateTimeOffset.UtcNow.UtcTicks;
                connection.Framed = true;

                if (!await HandleFrameAsync(connection, frame, token)) break;
            }
        }
        catch (Exception ex) when (LogUnexpectedReceiveFault(ex)) { throw; }
        catch (OperationCanceledException) { }
    }

    private async Task<bool> HandleFrameAsync(Connection connection, ApiFrame frame, CancellationToken token)
    {
        var message = ParseMessage(frame.Type, frame.Payload);
        if (message == null) return true;
        if (message is DisconnectResponse) return false;

        if (IsInvalidPasswordResponse(message))
        {
            logger.LogError("[ESPHome:{Host}] Authentication failed: invalid password", host);
            OnAuthenticationFailed?.Invoke();
            return false;
        }

        if (OnMessageReceived != null)
        {
            await OnMessageReceived(message, connection.Generation, token);
        }

        return true;
    }

#pragma warning disable CS0612
    private static bool IsInvalidPasswordResponse(IMessage message) =>
        message is AuthenticationResponse auth && auth.InvalidPassword;
#pragma warning restore CS0612

    private bool LogUnexpectedReceiveFault(Exception exception)
    {
        if (exception is not (OperationCanceledException or ApiFramingException))
        {
            logger.LogError(exception, "[ESPHome:{Host}] Error in receive loop", host);
        }

        return false;
    }

#pragma warning disable CS0612
    private static int GetMessageType(IMessage message) => message switch
    {
        HelloRequest => 1,
        HelloResponse => 2,
        AuthenticationRequest => 3,
        AuthenticationResponse => 4,
        DisconnectRequest => 5,
        DisconnectResponse => 6,
        PingRequest => 7,
        PingResponse => 8,
        DeviceInfoRequest => 9,
        DeviceInfoResponse => 10,
        ListEntitiesRequest => 11,
        SubscribeStatesRequest => 20,
        CoverCommandRequest => 30,
        FanCommandRequest => 31,
        LightCommandRequest => 32,
        SwitchCommandRequest => 33,
        LockCommandRequest => 60,
        ClimateCommandRequest => 48,
        SubscribeBluetoothLEAdvertisementsRequest => 66,
        UnsubscribeBluetoothLEAdvertisementsRequest => 87,
        _ => throw new NotSupportedException($"Message type {message.GetType().Name} not supported")
    };

    private static IMessage? ParseMessage(int type, byte[] data) => type switch
    {
        1 => HelloRequest.Parser.ParseFrom(data),
        2 => HelloResponse.Parser.ParseFrom(data),
        3 => AuthenticationRequest.Parser.ParseFrom(data),
        4 => AuthenticationResponse.Parser.ParseFrom(data),
#pragma warning restore CS0612
        5 => DisconnectRequest.Parser.ParseFrom(data),
        6 => DisconnectResponse.Parser.ParseFrom(data),
        7 => PingRequest.Parser.ParseFrom(data),
        8 => PingResponse.Parser.ParseFrom(data),
        9 => DeviceInfoRequest.Parser.ParseFrom(data),
        10 => DeviceInfoResponse.Parser.ParseFrom(data),
        12 => ListEntitiesBinarySensorResponse.Parser.ParseFrom(data),
        13 => ListEntitiesCoverResponse.Parser.ParseFrom(data),
        14 => ListEntitiesFanResponse.Parser.ParseFrom(data),
        15 => ListEntitiesLightResponse.Parser.ParseFrom(data),
        16 => ListEntitiesSensorResponse.Parser.ParseFrom(data),
        17 => ListEntitiesSwitchResponse.Parser.ParseFrom(data),
        18 => ListEntitiesTextSensorResponse.Parser.ParseFrom(data),
        19 => ListEntitiesDoneResponse.Parser.ParseFrom(data),
        46 => ListEntitiesClimateResponse.Parser.ParseFrom(data),
        21 => BinarySensorStateResponse.Parser.ParseFrom(data),
        22 => CoverStateResponse.Parser.ParseFrom(data),
        23 => FanStateResponse.Parser.ParseFrom(data),
        24 => LightStateResponse.Parser.ParseFrom(data),
        25 => SensorStateResponse.Parser.ParseFrom(data),
        26 => SwitchStateResponse.Parser.ParseFrom(data),
        27 => TextSensorStateResponse.Parser.ParseFrom(data),
        47 => ClimateStateResponse.Parser.ParseFrom(data),
        58 => ListEntitiesLockResponse.Parser.ParseFrom(data),
        59 => LockStateResponse.Parser.ParseFrom(data),
        93 => BluetoothLERawAdvertisementsResponse.Parser.ParseFrom(data),
        _ => null
    };

    public async ValueTask DisposeAsync()
    {
        if (cts != null)
        {
            await cts.CancelAsync();
        }

        if (connectionLoop != null)
        {
            try { await connectionLoop; }
            catch (OperationCanceledException) when (cts?.IsCancellationRequested == true) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "[ESPHome:{Host}] Connection loop faulted during disposal", host);
            }
        }

        cts?.Dispose();
        CleanupConnection();
    }

    private sealed class Connection(TcpClient client, NetworkStream stream, ApiFrameTransport transport, int generation)
    {
        private long lastMessageTicks;
        private volatile bool framed;
        private volatile bool closed;

        public TcpClient Client { get; } = client;
        public NetworkStream Stream { get; } = stream;
        public ApiFrameTransport Transport { get; } = transport;
        public int Generation { get; } = generation;

        public bool Framed { get => framed; set => framed = value; }

        public bool Closed => closed;

        public void Close()
        {
            closed = true;
            Stream.Dispose();
            Client.Dispose();
        }

        public long LastMessageTicks
        {
            get => Volatile.Read(ref lastMessageTicks);
            set => Volatile.Write(ref lastMessageTicks, value);
        }
    }

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "[ESPHome:{Host}] Connecting ({Mode})...")]
    private static partial void LogConnecting(ILogger logger, string host, string mode);

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "[ESPHome:{Host}] Encrypted session established with node {Node}")]
    private static partial void LogEncryptedSessionEstablished(ILogger logger, string host, string node);
}

internal enum ApiTransportChoice
{
    Plaintext,
    Encrypted,
    WaitForKey,
}
