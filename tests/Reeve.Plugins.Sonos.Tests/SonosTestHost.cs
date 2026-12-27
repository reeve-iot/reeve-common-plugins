using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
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

    public SonosSpeaker Speaker(FakeRoom room)
    {
        var speaker = new SonosSpeaker(room.Description, new SonosSoapClient(Household.CreateHttpClient(), Clock), Host, lease: null,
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

internal static class UnmappedExtensions
{
    public static string? Vendor(this MediaPlayerDevice device, string key) =>
        device.UnmappedProperties?.FirstOrDefault(p => p.Key == key)?.CurrentValue;
}
