using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.TpLink.Simulator;

namespace Reeve.Plugins.TpLink.Tests;

internal static class Loopback
{
    private static readonly byte Process = (byte)RandomNumberGenerator.GetInt32(1, 250);
    private static int next = 256;

    public static IPAddress Next()
    {
        var value = Interlocked.Increment(ref next);
        return new IPAddress([127, Process, (byte)(value >> 8), (byte)value]);
    }
}

internal sealed class RecordingLogger : ILogger
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
}

internal sealed class DirectEgress : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) =>
        new(new SocketsHttpHandler { UseProxy = false }) { Timeout = options?.Timeout ?? TimeSpan.FromSeconds(100) };
}

internal sealed class Rig : IAsyncDisposable
{
    public static readonly Guid InstanceId = Guid.Parse("7a1f3c9e-2b64-4d0a-9c11-5e8f0a6b7d22");

    private readonly bool ownsDevices;

    public Rig(
        IReadOnlyList<SimulatedDevice> devices, Action<Dictionary<string, string>>? configure = null, IPluginConnectionOwnership? ownership = null,
        FakePluginHostServices? host = null, TimeProvider? clock = null, Func<Timings, Timings>? time = null, bool ownsDevices = true, bool broadcast = false,
        int maxDevices = 128, int maxSearchAnswers = 2048, IPAddress? junkFrom = null, bool refusable = false, IHttpEgress? egress = null)
    {
        Devices = devices;
        this.ownsDevices = ownsDevices;
        Host = host ?? NewHost(Log);
        if (egress is not null)
        {
            Host.With(egress);
        }

        if (ownership is not null)
        {
            Host.With(ownership);
        }

        var config = new Dictionary<string, string>
        {
            [TpLinkConfig.EmailKey] = Account.Example.Email,
            [TpLinkConfig.PasswordKey] = Account.Example.Password,
            [TpLinkConfig.DiscoveryModeKey] = broadcast ? TpLinkConfig.DiscoveryModeSearch : TpLinkConfig.DiscoveryModeListed,
            [TpLinkConfig.AddressesKey] = broadcast ? "" : string.Join(",", devices.Select(device => device.DiscoveryEndPoint.Address)),
        };
        configure?.Invoke(config);
        Refusing = refusable ? new RefusingHost(Host) : null;
        Plugin = new TpLinkPlugin(InstanceId, config, Refusing is { } wrapped ? wrapped : Host)
        {
            Timings = time is null ? Quick : time(Quick),
            Clock = clock ?? TimeProvider.System,
            MaxDevices = maxDevices,
            MaxSearchAnswers = maxSearchAnswers,
            Broadcasts = () => [.. devices.Select(device => device.DiscoveryEndPoint.Address), .. junkFrom is null ? [] : new[] { junkFrom }],
        };
    }

    public static Timings Quick { get; } = new()
    {
        Request = TimeSpan.FromSeconds(2),
        Poll = TimeSpan.FromMilliseconds(40),
        FollowerRetry = TimeSpan.FromMilliseconds(30),
        FirstRetry = TimeSpan.FromMilliseconds(20),
        LongestRetry = TimeSpan.FromMilliseconds(60),
        UnusableRetry = TimeSpan.FromMinutes(15),
        ConfirmPause = TimeSpan.FromMilliseconds(20),
        ScanRepeat = TimeSpan.FromMilliseconds(30),
        ScanQuiet = TimeSpan.FromMilliseconds(120),
        ShortestScanGap = TimeSpan.FromMilliseconds(50),
    };

    public RecordingLogger Log { get; } = new();

    public IReadOnlyList<SimulatedDevice> Devices { get; }

    public SimulatedDevice Device => Devices[0];

    public FakePluginHostServices Host { get; }

    public RefusingHost? Refusing { get; }

    public TpLinkPlugin Plugin { get; }

    public RecordingDeviceEventSink Events => Host.DeviceEventSink;

    public string SourceId => SourceOf(Device);

    public static string SourceOf(SimulatedDevice device) => "tplink-" + Convert.ToHexStringLower(device.Face.Mac);

    public static SimulatedDevice Simulate(string kind, byte lastMacByte = 1) => Showcase.Create(kind, Loopback.Next(), new Ports(9999, 20002, 0), lastMacByte);

    public static FakePluginHostServices NewHost(ILogger? logger = null)
    {
        var host = new FakePluginHostServices(logger);
        return host.With<IHttpEgress>(new DirectEgress()).With<IObjectStorageAccess>(new StorageAccess(host.InMemoryObjectStorage));
    }

    public static FakePluginHostServices HostSharingStorageWith(FakePluginHostServices other) =>
        new FakePluginHostServices().With<IHttpEgress>(new DirectEgress()).With<IObjectStorageAccess>(new StorageAccess(other.InMemoryObjectStorage));

    public static async Task<Rig> ServingAsync(string kind, Action<Dictionary<string, string>>? configure = null, Func<Timings, Timings>? time = null)
    {
        var rig = new Rig([Simulate(kind)], configure, time: time);
        await rig.StartAsync();
        await rig.HasStateAsync();
        return rig;
    }

    public Task StartAsync() => Plugin.StartAsync(CancellationToken.None);

    public Task HasStateAsync(SimulatedDevice? device = null) =>
        Wait.Until(() => StatesOf(device).Count > 0, "a state is published", Describe);

    public string Describe() => $"{Plugin.GetHealth()}\n{string.Join('\n', Log.Lines)}";

    public IReadOnlyList<CanonicalDevice> StatesOf(SimulatedDevice? device = null) =>
        [.. Events.CanonicalStateChanges.Where(change => change.DeviceSourceId == SourceOf(device ?? Device)).Select(change => change.State)];

    public T Last<T>(SimulatedDevice? device = null) where T : CanonicalDevice => (T)StatesOf(device)[^1];

    public bool? LastAvailability(SimulatedDevice? device = null) =>
        Events.AvailabilityChanges.LastOrDefault(change => change.DeviceSourceId == SourceOf(device ?? Device))?.Online;

    public async Task NextStateAsync(SimulatedDevice? device = null)
    {
        var seen = StatesOf(device).Count;
        await Wait.Until(() => StatesOf(device).Count > seen, "another state is published", Describe);
    }

    public Task SendAsync(params DeviceCommandValue[] values) => SendToAsync(Device, values);

    public Task SendToAsync(SimulatedDevice device, params DeviceCommandValue[] values) =>
        Plugin.SendDeviceCommandAsync(
            SourceOf(device),
            new DeviceCommand(values[0].Key.Split('.')[0] switch { "light" => DeviceType.Light, "switch" => DeviceType.Switch, _ => DeviceType.Outlet }, values),
            CancellationToken.None);

    public static DeviceCommandValue Socket(int number, bool on) => DeviceCommandValue.Toggle($"outlet.channels[{number}].isOn", on);

    public async ValueTask DisposeAsync()
    {
        await Plugin.DisposeAsync();
        if (ownsDevices)
        {
            foreach (var device in Devices)
            {
                await device.DisposeAsync();
            }
        }
    }

    private sealed class StorageAccess(IObjectStorage storage) : IObjectStorageAccess
    {
        public IObjectStorage Storage => storage;
    }
}

internal static class Wait
{
    public static async Task Until(Func<bool> condition, string what, Func<string>? describe = null)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!condition())
        {
            if (patience.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting until {what}. {describe?.Invoke()}");
            }

            await Task.Delay(5);
        }
    }
}
