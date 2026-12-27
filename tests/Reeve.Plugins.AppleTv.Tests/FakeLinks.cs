using AppleTvControlLibrary.Mrp.Protobuf;
using AppleTvControlLibrary.Protocol;
using Reeve.Plugins.AppleTv.Links;

namespace Reeve.Plugins.AppleTv.Tests;

internal sealed class FakeCompanion : ICompanionLink
{
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public event Action? Changed;

    public List<string> Sent { get; } = [];

    public Exception? Failure { get; set; }

    public TaskCompletionSource? Stuck { get; set; }

    public int AppReads { get; private set; }

    public Task Closed => closed.Task;

    public bool Disposed { get; private set; }

    public SystemStatus Status { get; set; } = SystemStatus.Awake;

    public double? Volume { get; set; }

    public bool? KeyboardFocused { get; set; }

    public IReadOnlyDictionary<string, string> Apps { get; set; } = new Dictionary<string, string> { ["com.netflix.Netflix"] = "Netflix" };

    public void RaiseChanged() => Changed?.Invoke();

    public void Close() => closed.TrySetResult();

    public Task ReadAppsAsync(CancellationToken cancellationToken)
    {
        AppReads++;
        return Task.CompletedTask;
    }

    private static async Task StuckAsync(TaskCompletionSource reached, CancellationToken cancellationToken)
    {
        reached.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private Task Record(string what)
    {
        if (Failure is not null) return Task.FromException(Failure);
        Sent.Add(what);
        return Task.CompletedTask;
    }

    public Task PressAsync(HidCommand key, TimeSpan hold, CancellationToken cancellationToken) =>
        Stuck is { } reached ? StuckAsync(reached, cancellationToken) : Record(hold > TimeSpan.Zero ? $"hold {key}" : $"press {key}");

    public Task ReleaseAsync(HidCommand key, CancellationToken cancellationToken) => Record($"release {key}");

    public Task ControlMediaAsync(MediaControlCommand command, CancellationToken cancellationToken) => Record($"media {command}");

    public Task SkipAsync(double seconds, CancellationToken cancellationToken) => Record($"skip {seconds}");

    public Task SetVolumeAsync(double percent, CancellationToken cancellationToken) => Record($"volume {percent}");

    public Task LaunchAsync(string bundleIdOrUrl, CancellationToken cancellationToken) => Record($"launch {bundleIdOrUrl}");

    public async Task<bool> EnterTextAsync(string text, bool replace, CancellationToken cancellationToken)
    {
        await Record($"text {text}");
        return true;
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        Close();
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeNowPlaying : INowPlayingLink
{
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public event Action? Changed;

    public List<string> Sent { get; } = [];

    public NowPlaying Current { get; set; } = new(PlaybackPhase.Idle);

    public Task Closed => closed.Task;

    public bool Disposed { get; private set; }

    public void RaiseChanged() => Changed?.Invoke();

    public void Close() => closed.TrySetResult();

    public NowPlaying Read() => Current;

    private Task Record(string what)
    {
        Sent.Add(what);
        return Task.CompletedTask;
    }

    public Task SendAsync(Command command, CancellationToken cancellationToken) => Record($"{command}");

    public Task SkipAsync(bool forward, CancellationToken cancellationToken) => Record(forward ? "forward" : "backward");

    public Task SeekAsync(double seconds, CancellationToken cancellationToken) => Record($"seek {seconds}");

    public Task SetShuffleAsync(bool shuffle, CancellationToken cancellationToken) => Record($"shuffle {shuffle}");

    public Task SetRepeatAsync(string repeat, CancellationToken cancellationToken) => Record($"repeat {repeat}");

    public Task SetVolumeAsync(double percent, CancellationToken cancellationToken) => Record($"volume {percent}");

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        Close();
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeConnector(Func<AppleTvSession> open) : IAppleTvConnector
{
    private int attempts;

    public int Attempts => Volatile.Read(ref attempts);

    public Task<AppleTvSession> ConnectAsync(AppleTvSettings settings, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref attempts);
        try
        {
            return Task.FromResult(open());
        }
        catch (Exception ex)
        {
            return Task.FromException<AppleTvSession>(ex);
        }
    }
}
