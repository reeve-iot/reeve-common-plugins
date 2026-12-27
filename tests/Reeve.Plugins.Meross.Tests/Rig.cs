using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.Meross.Tests;

internal sealed class Rig : IAsyncDisposable
{
    public const string Root = "meross:" + MerossSimulator.Uuid;

    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(20);

    public Rig(string fixture, string key = MerossSimulator.Key, IPluginConnectionOwnership? ownership = null, bool grantHttp = true,
        TimeSpan? pollInterval = null)
    {
        Device = new MerossSimulator(fixture);
        Host = new FakePluginHostServices();
        if (grantHttp)
        {
            Host.With<IHttpEgress>(Device);
        }

        if (ownership is not null)
        {
            Host.With(ownership);
        }

        var services = new FaultableHost(Host);
        Events = services.Events;
        Plugin = new MerossPlugin(
            Guid.NewGuid(),
            new Dictionary<string, string> { [MerossConfig.HostKey] = "192.0.2.20", [MerossConfig.KeyKey] = key },
            services)
        {
            PollIntervalOverride = pollInterval ?? Fast,
            RetryBaseDelay = Fast,
            RefusedRetryDelay = Fast,
            FollowerRetryInterval = Fast,
        };
    }

    public MerossSimulator Device { get; }

    public FakePluginHostServices Host { get; }

    public MerossPlugin Plugin { get; }

    public FaultableEvents Events { get; }

    public RecordingDeviceEventSink Sink => Host.DeviceEventSink;

    public static async Task<Rig> StartedAsync(string fixture)
    {
        var rig = new Rig(fixture);
        await rig.StartAsync();
        return rig;
    }

    public async Task StartAsync()
    {
        await Plugin.StartAsync(CancellationToken.None);
        await Eventually(() => Plugin.IsLeader && Plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the first poll is published");
    }

    public T Described<T>(string sourceId = Root)
        where T : TypedDiscoveredDevice =>
        (T)Sink.Discovered.Last(device => device.SourceId == sourceId);

    public T State<T>(string sourceId = Root)
        where T : CanonicalDevice =>
        (T)Sink.CanonicalStateChanges.Last(change => change.DeviceSourceId == sourceId).State;

    public Task SendAsync(DeviceCommandValue value, DeviceType type, string sourceId = Root) =>
        Plugin.SendDeviceCommandAsync(sourceId, DeviceCommand.Single(type, value), CancellationToken.None);

    public async Task Eventually(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}. Health: {Plugin.GetHealth().Message}");
            }

            await Task.Delay(5);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Plugin.DisposeAsync();
        Host.Dispose();
        Device.Dispose();
    }
}
