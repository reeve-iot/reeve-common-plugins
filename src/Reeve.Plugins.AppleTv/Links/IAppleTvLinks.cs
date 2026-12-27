using AppleTvControlLibrary.Mrp.Protobuf;
using AppleTvControlLibrary.Protocol;

namespace Reeve.Plugins.AppleTv.Links;

internal interface IAppleTvConnector
{
    Task<AppleTvSession> ConnectAsync(AppleTvSettings settings, CancellationToken cancellationToken);
}

internal sealed record AppleTvSession(ICompanionLink Companion, INowPlayingLink? NowPlaying) : IAsyncDisposable
{
    public Task Closed => NowPlaying is null ? Companion.Closed : Task.WhenAny(Companion.Closed, NowPlaying.Closed);

    public async ValueTask DisposeAsync()
    {
        if (NowPlaying is not null) await NowPlaying.DisposeAsync().ConfigureAwait(false);
        await Companion.DisposeAsync().ConfigureAwait(false);
    }
}

internal interface ICompanionLink : IAsyncDisposable
{
    event Action? Changed;

    Task Closed { get; }

    SystemStatus Status { get; }

    double? Volume { get; }

    bool? KeyboardFocused { get; }

    IReadOnlyDictionary<string, string> Apps { get; }

    Task ReadAppsAsync(CancellationToken cancellationToken);

    Task PressAsync(HidCommand key, TimeSpan hold, CancellationToken cancellationToken);

    Task ReleaseAsync(HidCommand key, CancellationToken cancellationToken);

    Task ControlMediaAsync(MediaControlCommand command, CancellationToken cancellationToken);

    Task SkipAsync(double seconds, CancellationToken cancellationToken);

    Task SetVolumeAsync(double percent, CancellationToken cancellationToken);

    Task LaunchAsync(string bundleIdOrUrl, CancellationToken cancellationToken);

    Task<bool> EnterTextAsync(string text, bool replace, CancellationToken cancellationToken);
}

internal interface INowPlayingLink : IAsyncDisposable
{
    event Action? Changed;

    Task Closed { get; }

    NowPlaying Read();

    Task SendAsync(Command command, CancellationToken cancellationToken);

    Task SkipAsync(bool forward, CancellationToken cancellationToken);

    Task SeekAsync(double seconds, CancellationToken cancellationToken);

    Task SetShuffleAsync(bool shuffle, CancellationToken cancellationToken);

    Task SetRepeatAsync(string repeat, CancellationToken cancellationToken);

    Task SetVolumeAsync(double percent, CancellationToken cancellationToken);
}

internal enum PlaybackPhase { Idle, Playing, Paused, Stopped, Loading }

internal static class RepeatTokens
{
    public const string Off = "off";
    public const string Track = "track";
    public const string All = "all";

    public static IReadOnlyList<string> Everything { get; } = [Off, Track, All];
}

internal sealed record NowPlaying(PlaybackPhase Phase)
{
    public bool? PoweredOn { get; init; }

    public double? Volume { get; init; }

    public string? AppId { get; init; }

    public string? AppName { get; init; }

    public string? Title { get; init; }

    public string? Artist { get; init; }

    public string? Album { get; init; }

    public string? Series { get; init; }

    public int? Season { get; init; }

    public int? Episode { get; init; }

    public int? Position { get; init; }

    public int? Duration { get; init; }

    public bool? Shuffle { get; init; }

    public string? Repeat { get; init; }
}
