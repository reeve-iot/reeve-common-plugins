using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Onvif.Simulator;

namespace Reeve.Plugins.Onvif.Tests;

internal sealed class Rig : IAsyncDisposable
{
    public static readonly Guid InstanceId = Guid.Parse("3d1f2b7e-6c0a-4a55-9f0b-1c2d3e4f5a6b");

    public static readonly OnvifTimings Fast = new()
    {
        Describe = TimeSpan.FromSeconds(30),
        Retry = TimeSpan.FromMilliseconds(50),
        QuickRetry = TimeSpan.FromMilliseconds(20),
        Pull = TimeSpan.FromMilliseconds(500),
        FirstPull = TimeSpan.FromMilliseconds(40),
        PullSpacing = TimeSpan.FromMilliseconds(10),
        Follow = TimeSpan.FromMilliseconds(10),
        Beat = TimeSpan.FromMilliseconds(40),
        LeaseProbe = TimeSpan.FromMilliseconds(30),
        LeaseRetry = TimeSpan.FromMilliseconds(30),
    };

    private Rig(OnvifSimulator simulator, TestHost host, OnvifPlugin plugin)
    {
        (Simulator, Host, Plugin) = (simulator, host, plugin);
        simulator.CallReceived += _ => host.Signal.Raise();
        if (host.TryGet<IPluginConnectionOwnership>() is FakeOwnership ownership)
        {
            ownership.Attempted += host.Signal.Raise;
        }
    }

    public OnvifSimulator Simulator { get; }

    public TestHost Host { get; }

    public OnvifPlugin Plugin { get; }

    public static string Camera => $"onvif-{InstanceId}";

    public static string Tamper => $"{Camera}-tamper";

    public static string Input => $"{Camera}-input-di_0";

    public static string Relay => $"{Camera}-relay-relay_0";

    public static async Task<Rig> StartAsync(
        Action<CameraModel>? model = null, Action<Dictionary<string, string>>? configure = null, TestHost? host = null,
        OnvifTimings? timings = null, Func<TestHost, TimeProvider>? clock = null)
    {
        var camera = new CameraModel();
        model?.Invoke(camera);
        var simulator = await OnvifSimulator.StartAsync(camera);
        host ??= new TestHost();
        var config = new Dictionary<string, string>
        {
            [OnvifConfig.HostKey] = simulator.Address.Host,
            [OnvifConfig.PortKey] = simulator.Address.Port.ToString(),
        };
        if (camera is { Username: { } username, Password: { } password })
        {
            (config[OnvifConfig.UsernameKey], config[OnvifConfig.PasswordKey]) = (username, password);
        }

        configure?.Invoke(config);
        var rig = new Rig(simulator, host, new OnvifPlugin(InstanceId, config, host)
        {
            Timings = timings ?? Fast,
            Clock = clock?.Invoke(host) ?? TimeProvider.System,
        });
        await rig.Plugin.StartAsync(CancellationToken.None);
        return rig;
    }

    public Task UntilAsync(Func<bool> holds, string what) => Host.Signal.UntilAsync(holds, what);

    public Task UntilOnlineAsync(string? sourceId = null, bool online = true) =>
        UntilAsync(() => Availability(sourceId ?? Camera) == online, $"{sourceId ?? Camera} online={online}");

    public bool? Availability(string sourceId) =>
        Host.Recorded.AvailabilityChanges.LastOrDefault(a => a.DeviceSourceId == sourceId)?.Online;

    public Task UntilHealthAsync(PluginHealthStatus status, string containing = "") =>
        UntilAsync(() => Plugin.GetHealth() is var health && health.Status == status
            && (health.Message ?? "").Contains(containing, StringComparison.Ordinal), $"health {status} with '{containing}'");

    public Task UntilStateAsync<T>(string sourceId, Func<T, bool> holds, string what) where T : CanonicalDevice =>
        UntilAsync(() => States<T>(sourceId).LastOrDefault() is { } state && holds(state), what);

    public IReadOnlyList<T> States<T>(string sourceId) where T : CanonicalDevice =>
        [.. Host.Recorded.CanonicalStateChanges.Where(change => change.DeviceSourceId == sourceId).Select(change => (T)change.State)];

    public T Discovered<T>(string sourceId) where T : TypedDiscoveredDevice =>
        (T)Host.Recorded.Discovered.Last(device => device.SourceId == sourceId);

    public IReadOnlyList<DeviceEventOccurredEvent> Events(string type) =>
        [.. Host.Recorded.DeviceEvents.Where(e => e.Event.EventType == type).Select(e => e.Event)];

    public Task UntilSubscribedAsync(int subscriptions = 1) =>
        UntilAsync(() => Simulator.CreatedSubscriptions >= subscriptions && Simulator.LiveSubscriptions == 1, $"{subscriptions} subscriptions");

    public Task UntilCalledAsync(string operation, int times) =>
        UntilAsync(() => Simulator.Count(operation) >= times, $"{times} {operation}");

    public Task SendAsync(string sourceId, params DeviceCommandValue[] values) =>
        ((IInputPlugin)Plugin).SendDeviceCommandAsync(sourceId, new DeviceCommand(DeviceType.Camera, values), CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        await Plugin.DisposeAsync();
        await Simulator.DisposeAsync();
    }
}

internal static class Say
{
    private const string VideoSource = "VideoSourceConfigurationToken";

    private static string Source(string rule, string source) => CameraModel.Item(VideoSource, $"vsc_{source}") + CameraModel.Item("Rule", rule);

    public static SimulatedState Motion(bool on, string source = "vs0") =>
        new("RuleEngine/CellMotionDetector/Motion",
            CameraModel.Item(VideoSource, $"vsc_{source}") + CameraModel.Item("VideoAnalyticsConfigurationToken", "va0")
            + CameraModel.Item("Rule", "MyMotionDetectorRule"), CameraModel.Item("IsMotion", Flag(on)));

    public static SimulatedState Person(bool on) =>
        new("RuleEngine/MyRuleDetector/PeopleDetect", CameraModel.Item("Source", "000"), CameraModel.Item("State", Flag(on)));

    public static SimulatedState Ring(bool on) =>
        new("RuleEngine/MyRuleDetector/Visitor", CameraModel.Item("Source", "000"), CameraModel.Item("State", Flag(on)));

    public static SimulatedState Tamper(bool on) =>
        new("RuleEngine/TamperDetector/Tamper",
            CameraModel.Item(VideoSource, "vsc_vs0") + CameraModel.Item("VideoAnalyticsConfigurationToken", "va0")
            + CameraModel.Item("Rule", "MyTamperDetectorRule"), CameraModel.Item("IsTamper", Flag(on)));

    public static SimulatedState Input(bool on) =>
        new("Device/Trigger/DigitalInput", CameraModel.Item("InputToken", "di_0"), CameraModel.Item("LogicalState", Flag(on)));

    public static SimulatedState Relay(bool on) =>
        new("Device/Trigger/Relay", CameraModel.Item("RelayToken", "relay_0"), CameraModel.Item("LogicalState", on ? "active" : "inactive"));

    public static SimulatedState Crossing(string rule, int objectId) =>
        new("RuleEngine/LineDetector/Crossed", Source(rule, "vs0"), CameraModel.Item("ObjectId", $"{objectId}"));

    private static string Flag(bool on) => on ? "true" : "false";
}
