using System.Globalization;
using System.Net;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.Broadlink.Simulator;

namespace Reeve.Plugins.Broadlink.Tests;

internal sealed class Rig : IAsyncDisposable
{
    public static readonly Guid InstanceId = Guid.Parse("7a1f3c9e-2b64-4d0a-9c11-5e8f0a6b7d21");

    private Rig(SimulatedDevice simulated, FakePluginHostServices host, BroadlinkPlugin plugin)
    {
        Simulated = simulated;
        Host = host;
        Plugin = plugin;
    }

    public SimulatedDevice Simulated { get; private set; }

    public FakePluginHostServices Host { get; }

    public BroadlinkPlugin Plugin { get; }

    public RecordingDeviceEventSink Events => Host.DeviceEventSink;

    public T Behaviour<T>() where T : IDeviceBehaviour => (T)Simulated.Behaviour;

    public string SourceId => "broadlink-" + Convert.ToHexString(Simulated.Mac).ToLowerInvariant();

    public CanonicalDevice LastState => Events.CanonicalStateChanges.Last().State;

    public TypedDiscoveredDevice LastDescriptor => Events.Discovered.Last();

    public static SimulatedDevice Simulate(string kind) => Showcase.Create(kind, IPAddress.Loopback, 0);

    public static Dictionary<string, string> ConfigFor(SimulatedDevice simulated) => new()
    {
        [BroadlinkConfig.HostKey] = "127.0.0.1",
        [BroadlinkConfig.PortKey] = simulated.EndPoint.Port.ToString(CultureInfo.InvariantCulture),
    };

    public static BroadlinkPlugin NewPlugin(SimulatedDevice simulated, IPluginHostServices host) =>
        new(InstanceId, ConfigFor(simulated), host)
        {
            PollIntervalOverride = TimeSpan.FromMilliseconds(40),
            ReconnectBackoffMin = TimeSpan.FromMilliseconds(20),
            ReconnectBackoffMax = TimeSpan.FromMilliseconds(40),
            FollowerRetryInterval = TimeSpan.FromMilliseconds(20),
            LearnWait = TimeSpan.FromMilliseconds(120),
            LearnPollInterval = TimeSpan.FromMilliseconds(15),
        };

    public static FakePluginHostServices NewHost()
    {
        var host = new FakePluginHostServices();
        return host.With<IObjectStorageAccess>(new StorageAccess(host.InMemoryObjectStorage));
    }

    public static async Task<Rig> StartAsync(
        string kind, Action<SimulatedDevice>? arrange = null, Action<BroadlinkPlugin>? configure = null)
    {
        var simulated = Simulate(kind);
        arrange?.Invoke(simulated);
        var host = NewHost();
        var plugin = NewPlugin(simulated, host);
        configure?.Invoke(plugin);
        var rig = new Rig(simulated, host, plugin);
        await plugin.StartAsync(CancellationToken.None);
        return rig;
    }

    public async Task<Rig> ConnectedAsync()
    {
        await Wait.Until(() => Events.CanonicalStateChanges.Count > 0, "the first state is published");
        return this;
    }

    public async Task NextStateAsync()
    {
        var seen = Events.CanonicalStateChanges.Count;
        await Wait.Until(() => Events.CanonicalStateChanges.Count > seen, "another state is published");
    }

    public async Task ReplaceDeviceAsync(byte lastMacByte, IDeviceBehaviour behaviour, bool keepsSession = false)
    {
        var gone = Simulated;
        await gone.DisposeAsync();
        Simulated = new SimulatedDevice(
            IPAddress.Loopback, gone.EndPoint.Port, gone.ProductId, [.. gone.Mac[..5], lastMacByte], "Another device", behaviour,
            keepsSession ? gone : null);
    }

    public Task WriteAsync(string key, string value) =>
        Plugin.SendDeviceCommandAsync(SourceId, key, $$"""{"{{key}}":"{{value}}"}""", CancellationToken.None);

    public Task SwitchAsync(int socket, bool on) => WriteSwitchAsync(SourceId, on, socket);

    public Task WriteSwitchAsync(string sourceId, bool on, int socket = 1) =>
        Plugin.SendDeviceCommandAsync(
            sourceId,
            DeviceCommand.Single(DeviceType.Outlet, DeviceCommandValue.Toggle($"outlet.channels[{socket}].isOn", on)),
            CancellationToken.None);

    public IInstanceActionFlow Flow(string actionId) => Plugin.InstanceActionFlows.Single(f => f.ActionId == actionId);

    public InstanceActionContext Context(string actionId, Dictionary<string, object?>? form = null, string formStep = "") => new()
    {
        FlowId = "flow-1",
        UserId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        PluginInstanceId = InstanceId,
        ActionId = actionId,
        PriorStepAnswers = form is null
            ? new Dictionary<string, IReadOnlyDictionary<string, object?>>()
            : new Dictionary<string, IReadOnlyDictionary<string, object?>> { [formStep] = form },
        HostServices = Host,
    };

    public async ValueTask DisposeAsync()
    {
        await Plugin.DisposeAsync();
        await Simulated.DisposeAsync();
        Host.Dispose();
    }

    private sealed class StorageAccess(IObjectStorage storage) : IObjectStorageAccess
    {
        public IObjectStorage Storage => storage;
    }
}

internal static class Wait
{
    public static async Task Until(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            await Task.Delay(10);
        }
    }
}
