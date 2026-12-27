using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Reeve.Plugins.AndroidTvRemote.Simulator;

public sealed record SimulatedTvOptions
{
    public string Name { get; init; } = "Simulated TV";

    public string Address { get; init; } = "02:00:00:00:00:01";

    public string? Subject { get; init; }

    public int Identity { get; init; }

    public byte[]? Greeting { get; init; }

    public IReadOnlyList<byte[]>? StateMessages { get; init; }

    public int RemotePort { get; init; }

    public int PairingPort { get; init; }

    public ulong Features { get; init; } = 639;

    public TimeSpan PingInterval { get; init; } = Timeout.InfiniteTimeSpan;

    public SslProtocols Protocols { get; init; } = SslProtocols.None;
}

public sealed record PressedKey(int Code, int Direction);

public sealed class SimulatedTv : IAsyncDisposable
{
    private static readonly byte[] PairingOk = [8, 2, 16, 200, 1];

    private static readonly ConcurrentDictionary<int, Lazy<RSAParameters>> KeysByIdentity = new();

    private readonly SimulatedTvOptions options;
    private readonly RSA key;
    private readonly X509Certificate2 certificate;
    private readonly HashSet<string> paired = [];
    private readonly ConcurrentQueue<PressedKey> keys = new();
    private readonly ConcurrentQueue<string> links = new();
    private readonly ConcurrentQueue<byte[]> received = new();
    private readonly ConcurrentDictionary<TvPeer, byte> remotes = new();
    private readonly ConcurrentDictionary<TvPeer, byte> pairings = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly Lock gate = new();
    private TcpListener? remoteListener;
    private TcpListener? pairingListener;
    private TaskCompletionSource changed = NewSignal();
    private int remotePort;
    private int pairingPort;
    private int connections;

    public SimulatedTv(SimulatedTvOptions? options = null)
    {
        this.options = options ?? new SimulatedTvOptions();
        remotePort = this.options.RemotePort;
        pairingPort = this.options.PairingPort;
        key = RSA.Create(KeysByIdentity.GetOrAdd(this.options.Identity, static _ => new Lazy<RSAParameters>(CreateKey)).Value);
        certificate = CreateCertificate(this.options, key);
        Start();
    }

    public int RemotePort => remotePort;

    public int PairingPort => pairingPort;

    public bool IsOn { get; private set; } = true;

    public int Level { get; private set; } = 10;

    public int MaxLevel { get; set; } = 60;

    public int LevelPerPress { get; set; } = 1;

    public bool IsMuted { get; private set; }

    public string App { get; private set; } = "com.example.launcher";

    public string? ShownCode { get; private set; }

    public ulong? AnsweredFeatures { get; private set; }

    public string? ClientName { get; private set; }

    public int UnansweredPings { get; private set; }

    public ulong? LastPong { get; private set; }

    public bool IgnoresCommands { get; set; }

    public bool IgnoresLinks { get; set; }

    public bool RefusesCommands { get; set; }

    public bool SaysNothing { get; set; }

    public bool KeepsVolumeToItself { get; set; }

    public bool RejectsEverySecret { get; set; }

    public bool ClosesWithoutAnAlert { get; set; }

    public Func<PressedKey, Task>? BeforeKey { get; set; }

    public Action? OnRemoteConnection { get; set; }

    public Action<string>? Log { get; set; }

    public Dictionary<string, string> LinksToApps { get; } = new(StringComparer.Ordinal)
    {
        ["https://video.example/title"] = "com.example.video",
    };

    public IReadOnlyList<PressedKey> Keys => [.. keys];

    public IReadOnlyList<string> Links => [.. links];

    public IReadOnlyList<byte[]> Received => [.. received];

    public int OpenRemotes => remotes.Count;

    public int OpenPairings => pairings.Count;

    public int Connections => Volatile.Read(ref connections);

    public async Task UntilAsync(Func<SimulatedTv, bool> holds, string what)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var next = Volatile.Read(ref changed).Task;
            if (holds(this)) return;
            try
            {
                await next.WaitAsync(patience.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"The simulated TV never saw: {what}.");
            }
        }
    }

    public void Start()
    {
        remoteListener = Listen(ref remotePort, ServeRemoteAsync);
        pairingListener = Listen(ref pairingPort, ServePairingAsync);
    }

    public void GoAway()
    {
        remoteListener?.Dispose();
        pairingListener?.Dispose();
        CloseRemotes();
        ClosePairings();
    }

    public void CloseRemotes()
    {
        foreach (var peer in remotes.Keys) peer.Close();
    }

    public void ClosePairings()
    {
        foreach (var peer in pairings.Keys) peer.Close();
    }

    public void ForgetClients()
    {
        lock (gate) paired.Clear();
        CloseRemotes();
    }

    public void Trust(X509Certificate2 client)
    {
        lock (gate) paired.Add(client.Thumbprint);
    }

    public Task SwitchAsync(bool on)
    {
        IsOn = on;
        return TellAsync(PowerReport());
    }

    public Task SetVolumeAsync(int level, bool muted)
    {
        (Level, IsMuted) = (level, muted);
        return TellAsync(VolumeReport());
    }

    public void ChangeQuietly(int level, bool muted) => (Level, IsMuted) = (level, muted);

    public Task OpenAppAsync(string app)
    {
        App = app;
        return TellAsync(AppReport());
    }

    public Task TellAsync(byte[] message) => SendRawAsync(TvBytes.Framed(message));

    public async Task SendRawAsync(byte[] bytes)
    {
        foreach (var peer in remotes.Keys) await peer.SendAsync(bytes);
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        GoAway();
    }

    private static RSAParameters CreateKey()
    {
        using var made = RSA.Create(2048);
        return made.ExportParameters(includePrivateParameters: true);
    }

    private static X509Certificate2 CreateCertificate(SimulatedTvOptions options, RSA key)
    {
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(options.Subject ?? $"atvremote/sim/sim/{options.Name}/{options.Address}");
        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2045, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
    }

    private TcpListener Listen(ref int port, Func<SslStream, Task> serve)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(() => AcceptAsync(listener, serve));
        return listener;
    }

    private async Task AcceptAsync(TcpListener listener, Func<SslStream, Task> serve)
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stopping.Token);
                Interlocked.Increment(ref connections);
                Raise();
                _ = Task.Run(() => HandleAsync(client, serve));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task HandleAsync(TcpClient client, Func<SslStream, Task> serve)
    {
        using var held = client;
        var tls = new SslStream(client.GetStream());
        await using var heldTls = tls;
        try
        {
            await serve(tls);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or AuthenticationException or ObjectDisposedException or InvalidOperationException or SocketException)
        {
            Log?.Invoke($"closed: {ex.GetType().Name}");
        }
    }

    private Task AcceptTlsAsync(SslStream tls, Func<X509Certificate2, bool> accepts) =>
        tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            ClientCertificateRequired = true,
            EnabledSslProtocols = options.Protocols,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, client, _, _) => client is X509Certificate2 known && accepts(known),
        }, stopping.Token);

    private async Task ServePairingAsync(SslStream tls)
    {
        await AcceptTlsAsync(tls, _ => true);
        var client = (X509Certificate2)tls.RemoteCertificate!;
        var peer = new TvPeer(tls);
        pairings.TryAdd(peer, 0);
        Raise();
        try
        {
            byte[]? secret = null;
            while (true)
            {
                var message = TvBytes.Read(await ReceiveAsync(tls));
                var (answer, next) = AnswerPairing(message, client, secret);
                secret = next;
                await peer.SendAsync(TvBytes.Framed(answer));
            }
        }
        finally
        {
            ShownCode = null;
            pairings.TryRemove(peer, out _);
            Raise();
        }
    }

    private async Task<byte[]> ReceiveAsync(SslStream tls)
    {
        var message = await TvBytes.ReceiveAsync(tls, stopping.Token);
        received.Enqueue(message);
        return message;
    }

    private (byte[] Answer, byte[]? Secret) AnswerPairing(IReadOnlyList<TvField> message, X509Certificate2 client, byte[]? secret)
    {
        if (message.Count != 3 || message[0] is not { Number: 1, Value: 2 } || message[1] is not { Number: 2, Value: 200 })
            return (PairingStatus(400), secret);
        switch (message[2].Number)
        {
            case 10:
                ClientName = message[2].Inner.Single(field => field.Number == 2).Text;
                return ([.. PairingOk, .. TvBytes.Block(11, TvBytes.Text(1, options.Name))], secret);
            case 20:
                return ([.. PairingOk, 162, 1, 8, 18, 4, 8, 3, 16, 6, 24, 1], secret);
            case 30 when message[2].Bytes.AsSpan().SequenceEqual<byte>([10, 4, 8, 3, 16, 6, 16, 1]):
                var shown = ShowCode(client);
                return ([.. PairingOk, 250, 1, 0], shown);
            case 30:
                return (PairingStatus(401), secret);
            case 40 when secret is not null && !RejectsEverySecret && message[2].Inner[0].Bytes!.AsSpan().SequenceEqual(secret):
                Trust(client);
                return ([.. PairingOk, .. TvBytes.Block(41, TvBytes.Block(1, secret))], secret);
            case 40:
                return (PairingStatus(402), secret);
            default:
                return (PairingStatus(400), secret);
        }
    }

    private static byte[] PairingStatus(ulong status) => [8, 2, .. TvBytes.Number(2, status)];

    private byte[] ShowCode(X509Certificate2 client)
    {
        var random = RandomNumberGenerator.GetBytes(2);
        using var theirs = client.GetRSAPublicKey()!;
        var them = theirs.ExportParameters(false);
        var us = key.ExportParameters(false);
        var secret = SHA256.HashData([.. them.Modulus!, .. them.Exponent!, .. us.Modulus!, .. us.Exponent!, .. random]);
        ShownCode = $"{secret[0]:X2}{random[0]:X2}{random[1]:X2}";
        Log?.Invoke($"code: {ShownCode}");
        return secret;
    }

    private bool IsPaired(X509Certificate2 client)
    {
        lock (gate) return paired.Contains(client.Thumbprint);
    }

    private async Task ServeRemoteAsync(SslStream tls)
    {
        OnRemoteConnection?.Invoke();
        await AcceptTlsAsync(tls, client => ClosesWithoutAnAlert || IsPaired(client));
        if (ClosesWithoutAnAlert) return;
        var peer = new TvPeer(tls);
        remotes.TryAdd(peer, 0);
        Raise();
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        var pings = PingAsync(peer, over.Token);
        try
        {
            if (!SaysNothing) await peer.SendAsync(TvBytes.Framed(Greeting()));
            while (true) await AnswerRemoteAsync(peer, TvBytes.Read(await ReceiveAsync(tls)));
        }
        finally
        {
            await over.CancelAsync();
            await pings;
            remotes.TryRemove(peer, out _);
            Raise();
        }
    }

    private byte[] Greeting() => options.Greeting ?? TvBytes.Block(1,
        TvBytes.Number(1, options.Features),
        TvBytes.Block(2,
            TvBytes.Text(1, "SIM-1"), TvBytes.Text(2, "Example"), TvBytes.Number(3, 1),
            TvBytes.Text(4, "11"), TvBytes.Text(5, "com.google.android.tv.remote.service"), TvBytes.Text(6, "5.2")));

    private async Task PingAsync(TvPeer peer, CancellationToken over)
    {
        if (options.PingInterval == Timeout.InfiniteTimeSpan) return;
        try
        {
            UnansweredPings = 0;
            using var timer = new PeriodicTimer(options.PingInterval);
            for (ulong count = 1; await timer.WaitForNextTickAsync(over); count++)
            {
                if (++UnansweredPings > 3)
                {
                    peer.Close();
                    return;
                }

                await peer.SendAsync(TvBytes.Framed(PingMessage(count)));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    public static byte[] PingMessage(ulong value) => TvBytes.Block(8, TvBytes.Number(1, value));

    private async Task AnswerRemoteAsync(TvPeer peer, IReadOnlyList<TvField> message)
    {
        var body = message.Single();
        switch (body.Number)
        {
            case 1:
                AnsweredFeatures = body.Inner.FirstOrDefault(field => field.Number == 1).Value;
                await peer.SendAsync(TvBytes.Framed([18, 0]));
                break;
            case 2 when options.StateMessages is { } recorded:
                foreach (var report in recorded) await peer.SendAsync(TvBytes.Framed(report));
                break;
            case 2:
                await peer.SendAsync(TvBytes.Framed(PowerReport()));
                if (!KeepsVolumeToItself) await peer.SendAsync(TvBytes.Framed(VolumeReport()));
                if (SeesApps) await peer.SendAsync(TvBytes.Framed(AppReport()));
                break;
            case 9:
                UnansweredPings = 0;
                LastPong = body.Inner[0].Value;
                break;
            case 10:
                await PressAsync(new PressedKey((int)body.Inner[0].Value, (int)body.Inner[1].Value));
                break;
            case 90:
                await LaunchAsync(body.Inner[0].Text);
                break;
        }

        Raise();
    }

    private bool SeesApps => (AnsweredFeatures & 4) != 0;

    private async Task PressAsync(PressedKey pressed)
    {
        keys.Enqueue(pressed);
        Log?.Invoke($"key: {pressed.Code} {pressed.Direction}");
        Raise();
        if (BeforeKey is { } before) await before(pressed);
        if (await RefusesAsync() || IgnoresCommands || pressed.Direction == 2) return;
        switch (pressed.Code)
        {
            case 24 or 25:
                Level = Math.Clamp(Level + (pressed.Code == 24 ? LevelPerPress : -LevelPerPress), 0, MaxLevel);
                await TellAsync(VolumeReport());
                break;
            case 164:
                await SetVolumeAsync(Level, !IsMuted);
                break;
            case 26:
                await SwitchAsync(!IsOn);
                break;
            case 3:
                await OpenAppAsync("com.example.launcher");
                break;
        }
    }

    private async Task LaunchAsync(string link)
    {
        const string market = "market://launch?id=";
        links.Enqueue(link);
        Log?.Invoke($"link: {link}");
        Raise();
        if (await RefusesAsync() || IgnoresCommands || IgnoresLinks) return;
        var app = link.StartsWith(market, StringComparison.Ordinal) ? link[market.Length..] : LinksToApps.GetValueOrDefault(link);
        if (app is null) return;
        App = app;
        if (SeesApps) await TellAsync(AppReport());
    }

    private async Task<bool> RefusesAsync()
    {
        if (RefusesCommands) await TellAsync(TvBytes.Block(3, TvBytes.Number(1, 1), TvBytes.Block(2)));
        return RefusesCommands;
    }

    private byte[] PowerReport() => TvBytes.Block(40, TvBytes.Number(1, IsOn ? 1UL : 0));

    private byte[] AppReport() => TvBytes.Block(20, TvBytes.Block(1, TvBytes.Text(12, App)));

    private byte[] VolumeReport() => TvBytes.Block(50,
        TvBytes.Number(1, 9), TvBytes.Number(2, 10), TvBytes.Text(3, "SIM-1"), TvBytes.Number(4, 1),
        TvBytes.Number(6, (ulong)MaxLevel), TvBytes.Number(7, (ulong)Level), TvBytes.Number(8, IsMuted ? 1UL : 0));

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Raise() => Interlocked.Exchange(ref changed, NewSignal()).TrySetResult();
}

internal sealed class TvPeer(SslStream stream)
{
    private readonly SemaphoreSlim writing = new(1, 1);

    public async Task SendAsync(byte[] bytes)
    {
        await writing.WaitAsync();
        try
        {
            await stream.WriteAsync(bytes);
        }
        finally
        {
            writing.Release();
        }
    }

    public void Close() => stream.Dispose();
}
