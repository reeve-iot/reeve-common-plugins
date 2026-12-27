using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.HomeKitController.IntegrationTests;

internal sealed class HomeKitTestHost : IPluginHostServices, IDeviceEventSink, IAsyncDisposable
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);
    private static readonly Guid Instance = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private readonly FakePluginHostServices inner;
    private readonly bool ownsInner;
    private readonly PluginHarness harness = new();
    private readonly StorageAccess storage;
    private readonly object gate = new();
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HomeKitTestHost(FakePluginHostServices? shared = null)
    {
        inner = shared ?? new FakePluginHostServices();
        ownsInner = shared is null;
        storage = new StorageAccess(inner.InMemoryObjectStorage);
    }

    public FakePluginHostServices Inner => inner;

    public RecordingDeviceEventSink Sink => inner.DeviceEventSink;

    public IInputPlugin Plugin { get; private set; } = null!;

    public IPluginAuditSink AuditSink => inner.AuditSink;

    public IDeviceEventSink DeviceEvents => this;

    public IMemoryCache Cache => inner.Cache;

    public ILogger Logger => inner.Logger;

    public IPluginIssueRegistry IssueRegistry => inner.IssueRegistry;

    public IPluginDataProtector DataProtector => inner.DataProtector;

    public string ReplicaId => inner.ReplicaId;

    public IReadOnlyCollection<string> GrantedPermissions => [PluginPermissions.Storage];

    public PluginDeviceTypeScope GrantedDeviceTypes => inner.GrantedDeviceTypes;

    public T? TryGet<T>() where T : class => storage as T ?? inner.TryGet<T>();

    public Task StartAsync(HapSimulatorFixture simulator) =>
        StartAsync(simulator.Host, simulator.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public async Task StartAsync(string address, string port)
    {
        var plugin = await harness.StartAsync(
            PluginDll(),
            new Dictionary<string, string>
            {
                ["Host"] = address,
                ["Port"] = port,
                ["PollIntervalSeconds"] = "10",
            },
            this,
            Instance).ConfigureAwait(false);
        Plugin = (IInputPlugin)plugin;
    }

    public Task<ConfigFlowResult> RunActionAsync(string actionId, Dictionary<string, object?> answers)
    {
        var flow = ((IInstanceActionFlowProvider)Plugin).InstanceActionFlows.Single(candidate => candidate.ActionId == actionId);
        return flow.SubmitAsync(flow.StartStep.Id, answers, new InstanceActionContext
        {
            FlowId = Guid.NewGuid().ToString(),
            UserId = Guid.NewGuid(),
            PluginInstanceId = Guid.NewGuid(),
            ActionId = actionId,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = this,
        }, CancellationToken.None);
    }

    public Task<ConfigFlowResult> PairAsync(string setupCode) =>
        RunActionAsync("pair", new Dictionary<string, object?> { ["SetupCode"] = setupCode });

    public TypedDiscoveredDevice Discovered(string name) =>
        Sink.Discovered.Last(device => device.FriendlyName == name);

    public T Discovered<T>(string name) where T : TypedDiscoveredDevice =>
        Sink.Discovered.OfType<T>().Last(device => device.FriendlyName == name);

    public T? Latest<T>(string name) where T : CanonicalDevice =>
        Sink.CanonicalStateChanges.Select(change => change.State).OfType<T>().LastOrDefault(state => state.FriendlyName == name);

    public Task SendAsync(string name, DeviceCommand command) =>
        Plugin.SendDeviceCommandAsync(Discovered(name).SourceId, command, CancellationToken.None);

    public async Task<T> WaitForAsync<T>(string name, Func<T, bool> condition) where T : CanonicalDevice
    {
        var deadline = DateTimeOffset.UtcNow + WaitLimit;
        while (true)
        {
            Task signal;
            lock (gate)
            {
                signal = changed.Task;
            }

            if (Latest<T>(name) is { } state && condition(state))
            {
                return state;
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException($"'{name}' did not reach the expected state within {WaitLimit.TotalSeconds:0} s. Latest: {Latest<T>(name)}");
            }

            await Task.WhenAny(signal, Task.Delay(remaining)).ConfigureAwait(false);
        }
    }

    public async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTimeOffset.UtcNow + WaitLimit;
        while (!condition())
        {
            Task signal;
            lock (gate)
            {
                signal = changed.Task;
            }

            if (condition())
            {
                return;
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException($"{what} did not happen within {WaitLimit.TotalSeconds:0} s.");
            }

            await Task.WhenAny(signal, Task.Delay(remaining)).ConfigureAwait(false);
        }
    }

    public async Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken)
    {
        await Sink.DeviceDiscoveredAsync(device, cancellationToken).ConfigureAwait(false);
        Pulse();
    }

    public async Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken)
    {
        await Sink.DeviceRemovedAsync(deviceSourceId, cancellationToken).ConfigureAwait(false);
        Pulse();
    }

    public async Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken)
    {
        await Sink.DeviceStateChangedAsync(deviceSourceId, stateJson, cancellationToken).ConfigureAwait(false);
        Pulse();
    }

    public async Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken)
    {
        await Sink.DeviceStateChangedAsync(deviceSourceId, state, rawVendorPayload, cancellationToken).ConfigureAwait(false);
        Pulse();
    }

    public async Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken)
    {
        await Sink.DeviceAvailabilityChangedAsync(deviceSourceId, online, cancellationToken).ConfigureAwait(false);
        Pulse();
    }

    public Task DeviceEventOccurredAsync(string deviceSourceId, DeviceEventOccurredEvent @event, string? rawPayload = null,
        DateTimeOffset? observedAtUtc = null, CancellationToken cancellationToken = default) =>
        Sink.DeviceEventOccurredAsync(deviceSourceId, @event, rawPayload, observedAtUtc, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await harness.DisposeAsync().ConfigureAwait(false);
        if (ownsInner)
        {
            inner.Dispose();
        }
    }

    private void Pulse()
    {
        TaskCompletionSource previous;
        lock (gate)
        {
            previous = changed;
            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        previous.TrySetResult();
    }

    private static string PluginDll()
    {
        var name = typeof(HomeKitControllerPluginFactory).Assembly.GetName().Name + ".dll";
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var repository = output.Parent!.Parent!.Parent!.Parent!.Parent!;
        var own = Path.Combine(repository.FullName, "src", "Reeve.Plugins.HomeKitController", "bin", output.Parent.Name, output.Name, name);
        return File.Exists(own) ? own : Path.Combine(AppContext.BaseDirectory, name);
    }

    private sealed class StorageAccess(IObjectStorage storage) : IObjectStorageAccess
    {
        public IObjectStorage Storage { get; } = storage;
    }
}
