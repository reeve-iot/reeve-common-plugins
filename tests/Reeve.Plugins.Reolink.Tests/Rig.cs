using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Reolink.Simulator;

namespace Reeve.Plugins.Reolink.Tests;

internal sealed class Rig : IAsyncDisposable
{
    public static readonly Guid InstanceId = Guid.Parse("7b0e6f0a-5c0c-4a43-9d0e-3a1f6a5b2c11");

    private readonly Signal _commands = new();

    private Rig(ReolinkSimulator simulator, TestHost host, ReolinkPlugin plugin)
    {
        (Simulator, Host, Plugin) = (simulator, host, plugin);
        simulator.CommandReceived += _ =>
        {
            _commands.Raise();
            host.Signal.Raise();
        };
        if (host.TryGet<Reeve.PluginAbstractions.Cluster.IPluginConnectionOwnership>() is FakeOwnership ownership)
        {
            ownership.Attempted += host.Signal.Raise;
        }
    }

    public ReolinkSimulator Simulator { get; }

    public TestHost Host { get; }

    public ReolinkPlugin Plugin { get; }

    public static string Camera(int channel = 0, string device = "ec71db000001") => $"reolink-{InstanceId}-{device}-ch{channel}";

    public static string Siren(int channel = 0, string device = "ec71db000001") => $"{Camera(channel, device)}-siren";

    public static async Task<Rig> StartAsync(
        SimulatedDevice device, TestHost? host = null, Action<Dictionary<string, string>>? configure = null,
        TimeSpan? describeInterval = null, TimeProvider? clock = null,
        Action<ReolinkSimulator>? prepare = null, TimeSpan? stopLimit = null)
    {
        var simulator = await ReolinkSimulator.StartAsync(device);
        prepare?.Invoke(simulator);
        host ??= new TestHost();
        var config = new Dictionary<string, string>
        {
            [ReolinkConfig.HostKey] = simulator.BaseAddress.Host,
            [ReolinkConfig.PortKey] = simulator.BaseAddress.Port.ToString(),
            [ReolinkConfig.UsernameKey] = device.Username,
            [ReolinkConfig.PasswordKey] = device.Password,
        };
        configure?.Invoke(config);
        var plugin = new ReolinkPlugin(InstanceId, config, host)
        {
            Clock = clock ?? TimeProvider.System,
            StopLimit = stopLimit ?? TimeSpan.FromSeconds(15),
            DetectionInterval = TimeSpan.FromMilliseconds(20),
            DescribeInterval = describeInterval ?? TimeSpan.FromMilliseconds(200),
            RetryInterval = TimeSpan.FromMilliseconds(30),
            FollowerRetryInterval = TimeSpan.FromMilliseconds(30),
        };
        var rig = new Rig(simulator, host, plugin);
        await plugin.StartAsync(CancellationToken.None);
        return rig;
    }

    public Task UntilAsync(Func<bool> holds, string what) => Host.Signal.UntilAsync(holds, what);

    public Task UntilOnlineAsync(string sourceId) =>
        UntilAsync(() => Host.Recorded.AvailabilityChanges.LastOrDefault(a => a.DeviceSourceId == sourceId) is { Online: true },
            $"{sourceId} online");

    public Task UntilFollowingAsync() => UntilHealthAsync(PluginHealthStatus.Healthy, ReolinkPlugin.FollowerNote);

    public Task UntilHealthAsync(PluginHealthStatus status, string? message = null) =>
        UntilAsync(
            () => Plugin.GetHealth() is var health && health.Status == status && (message is null || health.Message == message),
            $"health {status}");

    public async Task AfterPollsAsync(int polls, string command = "GetEvents")
    {
        var target = Simulator.Received.Count(r => r.Command == command) + polls + 1;
        await _commands.UntilAsync(() => Simulator.Received.Count(r => r.Command == command) >= target,
            $"{polls} more {command} polls");
    }

    public T State<T>(string sourceId) where T : CanonicalDevice =>
        (T)Host.Recorded.CanonicalStateChanges.Last(change => change.DeviceSourceId == sourceId).State;

    public T Discovered<T>(string sourceId) where T : TypedDiscoveredDevice =>
        (T)Host.Recorded.Discovered.Last(device => device.SourceId == sourceId);

    public IReadOnlyList<DeviceEventOccurredEvent> Events(string sourceId, string type) =>
        [.. Host.Recorded.DeviceEvents.Where(e => e.DeviceSourceId == sourceId && e.Event.EventType == type).Select(e => e.Event)];

    public Task SendAsync(string sourceId, DeviceType type, params DeviceCommandValue[] values) =>
        ((IInputPlugin)Plugin).SendDeviceCommandAsync(sourceId, new DeviceCommand(type, values), CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        await Plugin.DisposeAsync();
        await Simulator.DisposeAsync();
    }
}
