using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.Sonos.Tests;

internal sealed class SonosTestHost : IAsyncDisposable
{
    public FakeHousehold Household { get; } = new();
    public FakePluginHostServices Host { get; } = new();
    public ManualTimeProvider Clock { get; } = new();
    public List<SonosMove> Moves { get; } = [];
    public HashSet<string> UndiscoveredUids { get; } = [];
    private readonly List<SonosSpeaker> speakers = [];

    public SonosSpeaker Speaker(FakeRoom room, IPluginConnectionLease? lease = null)
    {
        var speaker = new SonosSpeaker(room.Description, new SonosSoapClient(Household.CreateHttpClient(), Clock), Host, lease,
            NullLogger.Instance, Clock,
            modelOf: uid => Household.Rooms.FirstOrDefault(r => r.Uid == uid && !UndiscoveredUids.Contains(uid))?.Model,
            onLeaseLost: _ => Task.CompletedTask, onMoved: Moves.Add);
        speakers.Add(speaker);
        return speaker;
    }

    public async Task<MediaPlayerDevice> PollAsync(FakeRoom room)
    {
        await Speaker(room).PollOnceAsync(forceFavorites: false, default);
        return StateOf(room);
    }

    public MediaPlayerDevice StateOf(FakeRoom room) =>
        (MediaPlayerDevice)Host.DeviceEventSink.CanonicalStateChanges.Last(c => c.DeviceSourceId == room.Uid).State;

    public async ValueTask DisposeAsync()
    {
        foreach (var speaker in speakers) await speaker.DisposeAsync();
        Host.Dispose();
    }
}

internal sealed class LosableLease : IPluginConnectionLease
{
    private volatile bool lost;

    public string ResourceId => "speaker";

    public void Lose() => lost = true;

    public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(!lost);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal static class UnmappedExtensions
{
    public static string? Vendor(this MediaPlayerDevice device, string key) =>
        device.UnmappedProperties?.FirstOrDefault(p => p.Key == key)?.CurrentValue;
}
