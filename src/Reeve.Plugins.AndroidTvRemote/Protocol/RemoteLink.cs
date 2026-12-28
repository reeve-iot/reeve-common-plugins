using System.Security.Cryptography.X509Certificates;
using Reeve.Plugins.AndroidTvRemote.Protocol.Remote;

namespace Reeve.Plugins.AndroidTvRemote.Protocol;

internal sealed record TvLinkTimes
{
    public static readonly TvLinkTimes Default = new();

    public TimeSpan Connect { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan Answer { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan FirstVolume { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan Write { get; init; } = TimeSpan.FromSeconds(5);
}

[Flags]
internal enum TvFeatures : uint
{
    None = 0,
    Ping = 1,
    Keys = 2,
    CurrentApp = 4,
    Power = 32,
    Volume = 64,
    AppLinks = 512,
}

internal enum KeyAction : uint
{
    Down = 1,
    Up = 2,
    Press = 3,
}

internal sealed record TvPairing(string Host, X509Certificate2 Certificate, string? TvFingerprint, bool ReadsCurrentApp);

internal sealed record TvState(bool? IsOn = null, uint Level = 0, uint MaxLevel = 0, bool IsMuted = false, string? App = null)
{
    public static readonly TimeSpan JustBeforeOn = TimeSpan.FromSeconds(1);

    public bool HasVolume => MaxLevel > 0;

    public bool VolumeIsCurrent { get; init; }

    public int VolumeReports { get; init; }

    public int Refusals { get; init; }

    public TimeSpan? WokenAt { get; init; }

    private TimeSpan OffSince { get; init; }

    private TimeSpan? VolumeInStandbyAt { get; init; }

    private (string Package, TimeSpan At)? AppInStandby { get; init; }

    public TvState WithPower(bool on, TimeSpan now)
    {
        if (on == IsOn) return this;
        if (!on)
            return this with { IsOn = false, App = null, VolumeIsCurrent = false, OffSince = now, VolumeInStandbyAt = null, AppInStandby = null };
        if (IsOn is null) return this with { IsOn = true };
        return this with
        {
            IsOn = true,
            WokenAt = now,
            VolumeIsCurrent = VolumeInStandbyAt is { } told && BelongsToTheWake(told, now),
            App = AppInStandby is { } app && BelongsToTheWake(app.At, now) ? app.Package : null,
        };
    }

    public TvState WithVolume(uint level, uint maxLevel, bool isMuted, TimeSpan now) => this with
    {
        Level = level,
        MaxLevel = maxLevel,
        IsMuted = isMuted,
        VolumeIsCurrent = IsOn is not false,
        VolumeInStandbyAt = IsOn is false ? now : null,
        VolumeReports = VolumeReports + 1,
    };

    public TvState WithApp(string package, TimeSpan now) =>
        IsOn is false ? this with { AppInStandby = (package, now) } : this with { App = package };

    private bool BelongsToTheWake(TimeSpan told, TimeSpan now) => told - OffSince > JustBeforeOn && now - told <= JustBeforeOn;
}

internal sealed class RemoteLink : IAsyncDisposable
{
    private const string PackageName = "androidtv-remote";
    private const string PackageVersion = "1.0.0";
    private const TvFeatures Supported =
        TvFeatures.Ping | TvFeatures.Keys | TvFeatures.CurrentApp | TvFeatures.Power | TvFeatures.Volume | TvFeatures.AppLinks;

    private readonly TvChannel channel;
    private readonly TvPairing pairing;
    private readonly TvLinkTimes times;
    private readonly TimeProvider clock;
    private readonly CancellationTokenSource stopping = new();
    private readonly TaskCompletionSource<Exception> closed = NewSignal<Exception>();
    private readonly long opened;
    private readonly Task reading;
    private volatile TaskCompletionSource<bool> changed = NewSignal<bool>();
    private volatile TvState state = new();
    private readonly Lock keys = new();
    private int heldKey;
    private Task keyUp = Task.CompletedTask;

    private RemoteLink(TvChannel channel, TvPairing pairing, TvLinkTimes times, TimeProvider clock)
    {
        this.channel = channel;
        this.pairing = pairing;
        this.times = times;
        this.clock = clock;
        opened = clock.GetTimestamp();
        reading = Task.Run(() => ReadAsync(stopping.Token), CancellationToken.None);
    }

    public event Action? Changed;

    public TvState State => state;

    public TvFeatures Features { get; private set; }

    public string? Model { get; private set; }

    public string? Vendor { get; private set; }

    public string TvFingerprint => TvIdentity.FingerprintOf(channel.TvCertificate);

    public X509Certificate2 TvCertificate => channel.TvCertificate;

    public TimeSpan Elapsed => clock.GetElapsedTime(opened);

    public Task<Exception> Closed => closed.Task;

    public static async Task<RemoteLink> ConnectAsync(
        TvPairing pairing, TvPorts ports, TvLinkTimes times, TimeProvider clock, CancellationToken cancellationToken,
        Func<Stream, Stream>? over = null)
    {
        var channel = await TvChannel.OpenAsync(
            pairing.Host, ports.Remote, pairing.Certificate, pairing.TvFingerprint, times.Connect, clock, cancellationToken, over).ConfigureAwait(false);
        var link = new RemoteLink(channel, pairing, times, clock);
        try
        {
            if (await link.WaitAsync(s => s.IsOn is not null, times.Answer, cancellationToken).ConfigureAwait(false) is null)
                throw new TvUnreachableException($"The TV at {pairing.Host} accepts the connection but does not tell its state. Restart the TV when this stays so.");
            await link.WaitAsync(s => s.VolumeReports > 0, times.FirstVolume, cancellationToken).ConfigureAwait(false);
            return link;
        }
        catch (Exception ex)
        {
            await link.DisposeAsync().ConfigureAwait(false);
            if (ex is TvLinkLostException)
                throw new TvUnreachableException(
                    $"The TV at {pairing.Host} ends the connection before it tells its state. When this stays so, it may have forgotten Reeve: edit the instance and pair it again.", ex);
            throw;
        }
    }

    public async Task<TvState?> WaitAsync(Func<TvState, bool> holds, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(limit, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        while (true)
        {
            var next = changed.Task;
            var seen = state;
            if (holds(seen)) return seen;
            if (closed.Task.IsCompleted) throw await closed.Task.ConfigureAwait(false);
            try
            {
                await Task.WhenAny(next, closed.Task).WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                var last = state;
                return holds(last) ? last : null;
            }
        }
    }

    public Task PressAsync(int key, KeyAction action) =>
        SendAsync(new RemoteMessage { Key = new KeyPress { Key = (uint)key, Action = (uint)action } });

    public Task HoldAsync(int key)
    {
        lock (keys)
        {
            heldKey = key;
            return PressAsync(key, KeyAction.Down);
        }
    }

    public Task ReleaseAsync()
    {
        lock (keys)
        {
            if (heldKey is 0) return keyUp;
            keyUp = PressAsync(heldKey, KeyAction.Up);
            heldKey = 0;
            return keyUp;
        }
    }

    public Task OpenAsync(string link) => SendAsync(new RemoteMessage { Link = new AppLink { Link = link } });

    private async Task SendAsync(RemoteMessage message)
    {
        using var limit = new CancellationTokenSource(times.Write, clock);
        try
        {
            await channel.SendAsync(message, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TvLinkLostException or OperationCanceledException)
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            throw ex as TvLinkLostException ?? new TvLinkLostException("The TV does not take messages any more.", ex);
        }
    }

    private async Task ReadAsync(CancellationToken ct)
    {
        using var silence = new CancellationTokenSource(times.Silence, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, silence.Token);
        Exception reason;
        try
        {
            while (true)
            {
                var message = await channel.ReceiveAsync(RemoteMessage.Parser, pairing.Host, linked.Token).ConfigureAwait(false);
                silence.CancelAfter(times.Silence);
                await TakeAsync(message).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex)
        {
            reason = new TvLinkLostException(ct.IsCancellationRequested ? "The connection to the TV was closed." : "The TV has gone silent.", ex);
        }
        catch (Exception ex)
        {
            reason = ex;
        }

        closed.TrySetResult(reason);
    }

    private async Task TakeAsync(RemoteMessage message)
    {
        if (message.Greeting is { } greeting) await GreetAsync(greeting).ConfigureAwait(false);
        if (message.Activation is not null)
            await SendAsync(new RemoteMessage { Activation = new Activation { Features = (uint)Features } }).ConfigureAwait(false);
        if (message.Ping is { } ping) await SendAsync(new RemoteMessage { Pong = ping }).ConfigureAwait(false);
        var before = state;
        var after = Merge(before, message);
        if (ReferenceEquals(after, before)) return;
        state = after;
        Interlocked.Exchange(ref changed, NewSignal<bool>()).TrySetResult(true);
        Changed?.Invoke();
    }

    private async Task GreetAsync(Greeting greeting)
    {
        var wanted = pairing.ReadsCurrentApp ? Supported : Supported & ~TvFeatures.CurrentApp;
        Features = (TvFeatures)greeting.Features & wanted;
        Model = greeting.Peer?.Model;
        Vendor = greeting.Peer?.Vendor;
        await SendAsync(new RemoteMessage
        {
            Greeting = new Greeting
            {
                Features = (uint)Features,
                Peer = new Peer { Kind = 1, SystemVersion = "1", Package = PackageName, Version = PackageVersion },
            },
        }).ConfigureAwait(false);
    }

    private TvState Merge(TvState state, RemoteMessage message)
    {
        var now = Elapsed;
        if (message.Power is { } power) state = state.WithPower(power.On, now);
        if (message.Volume is { } volume) state = state.WithVolume(volume.Level, volume.Max, volume.Muted, now);
        if (message.TextInput?.App?.Package is { Length: > 0 } app) state = state.WithApp(app, now);
        if (message.Refusal is { Refused: true }) state = state with { Refusals = state.Refusals + 1 };
        return state;
    }

    private static TaskCompletionSource<T> NewSignal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        if (!closed.Task.IsCompleted) await ReleaseAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await stopping.CancelAsync().ConfigureAwait(false);
        await channel.DisposeAsync().ConfigureAwait(false);
        await reading.ConfigureAwait(false);
        stopping.Dispose();
    }
}
