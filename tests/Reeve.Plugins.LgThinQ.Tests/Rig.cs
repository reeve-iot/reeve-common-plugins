using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.LgThinQ.Simulator;

namespace Reeve.Plugins.LgThinQ.Tests;

internal sealed class Rig : IAsyncDisposable
{
    private LgThinQPlugin? plugin;

    public Rig(params string[] fixtures)
    {
        Cloud = new SimulatedThinQCloud();
        Cloud.Changed += Signal.Raise;
        Cloud.Push.Changed += Signal.Raise;
        Cloud.Appliances.AddRange(fixtures.Select(Load));
        Ownership = new SimulatedOwnership(Signal);
        Host = new TestHost(Cloud, Signal, Settings, Ownership);
    }

    private int steps;
    private int waits;

    public SimulatedThinQCloud Cloud { get; }

    public Signal Signal { get; } = new();

    public ShiftedClock Clock { get; } = new();

    public StoredSettings Settings { get; } = new();

    public SimulatedOwnership Ownership { get; }

    public Guid InstanceId { get; } = Guid.NewGuid();

    public TimeSpan ConfirmationDelay { get; init; } = TimeSpan.Zero;

    public TimeSpan FollowerRetryInterval { get; init; } = TimeSpan.FromMilliseconds(5);

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public Func<Uri, bool> IsPushServer { get; init; } = server => server.IsLoopback;

    public Dictionary<string, string> Config { get; } = new()
    {
        [LgThinQConfig.AccessTokenKey] = SimulatedThinQCloud.AccessToken,
        [LgThinQConfig.ApiKeyKey] = SimulatedThinQCloud.ApiKey,
        [LgThinQConfig.CountryKey] = SimulatedThinQCloud.Country,
    };

    public TestHost Host { get; private set; }

    public LgThinQPlugin Plugin => plugin ??= Create(Host);

    public SimulatedAppliance Appliance => Cloud.Appliances[0];

    public string Source => $"lg-thinq:{Appliance.Id}";

    public int Steps => Volatile.Read(ref steps);

    public int Waits => Volatile.Read(ref waits);

    public int Restarts => Host.Log.Lines.Count(line => line.Contains("ended unexpectedly", StringComparison.Ordinal));

    public RecordingDeviceEventSink Sink => Host.Recorded;

    public PluginHealthReport Health => Plugin.GetHealth();

    public static async Task<Rig> StartedAsync(params string[] fixtures)
    {
        var rig = new Rig(fixtures);
        await rig.StartAsync();
        return rig;
    }

    public static SimulatedAppliance Load(string fixture) => new(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));

    public LgThinQPlugin Create(IPluginHostServices host) => new(InstanceId, Config, host)
    {
        Clock = Clock,
        CommandSpacing = TimeSpan.Zero,
        ConfirmationDelay = ConfirmationDelay,
        FollowerRetryInterval = FollowerRetryInterval,
        IsPushServer = IsPushServer,
        StepCompleted = CountStep,
        Waiting = CountWait,
        RequestTimeout = RequestTimeout,
    };

    public async Task StartAsync()
    {
        await Plugin.StartAsync(CancellationToken.None);
        await Signal.UntilAsync(
            () => Volatile.Read(ref steps) > 0 && Health.Status == PluginHealthStatus.Healthy && Cloud.Push.ConnectedClient is not null
                && Cloud.Appliances.TrueForAll(appliance => Sink.CanonicalStateChanges.Any(change => change.DeviceSourceId.Contains(appliance.Id))),
            "a healthy instance with every appliance published");
    }

    public async Task RestartAsync()
    {
        await Plugin.DisposeAsync();
        await Signal.UntilAsync(() => Cloud.Push.ConnectedClient is null, "the old push connection closed");
        Volatile.Write(ref steps, 0);
        Host = new TestHost(Cloud, Signal, Settings, Ownership);
        plugin = null;
    }

    public async Task StepAsync(TimeSpan time)
    {
        Clock.Advance(time);
        for (var round = 0; round < 2; round++)
        {
            var before = Volatile.Read(ref steps);
            Plugin.Wake();
            await Signal.UntilAsync(() => Volatile.Read(ref steps) > before, "a step that began after the clock moved");
        }
    }

    public Task UntilLoggedAsync(string text) =>
        Signal.UntilAsync(() => Host.Log.Lines.Any(line => line.Contains(text, StringComparison.Ordinal)), text);

    private void CountStep()
    {
        Interlocked.Increment(ref steps);
        Signal.Raise();
    }

    private void CountWait()
    {
        Interlocked.Increment(ref waits);
        Signal.Raise();
    }

    public Task PassAsync(TimeSpan time, Func<bool> until, string what)
    {
        Clock.Advance(time);
        Plugin.Wake();
        return Signal.UntilAsync(until, what);
    }

    public T Described<T>(string suffix = "")
        where T : TypedDiscoveredDevice => (T)Sink.Discovered.Last(device => device.SourceId == Source + suffix);

    public T State<T>(string suffix = "")
        where T : CanonicalDevice => (T)Sink.CanonicalStateChanges.Last(change => change.DeviceSourceId == Source + suffix).State;

    public Task UntilStateAsync<T>(Func<T, bool> holds, string what, string suffix = "")
        where T : CanonicalDevice => Signal.UntilAsync(() => holds(State<T>(suffix)), what);

    public Task SendAsync(DeviceType type, string suffix, params DeviceCommandValue[] values) =>
        Plugin.SendDeviceCommandAsync(Source + suffix, new DeviceCommand(type, values), CancellationToken.None);

    public Task SendAsync(DeviceType type, params DeviceCommandValue[] values) => SendAsync(type, string.Empty, values);

    public int CallsTo(string path) => Cloud.Calls().Count(call => call.Path.Contains(path, StringComparison.Ordinal));

    public async ValueTask DisposeAsync()
    {
        await Plugin.DisposeAsync();
        await ((IAsyncDisposable)Cloud).DisposeAsync();
    }
}
